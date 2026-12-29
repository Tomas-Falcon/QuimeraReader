using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.Infrastructure;
using QuimeraReader.Infrastructure.Services;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Application.Common;

namespace QuimeraReader.API.BackgroundServices;

public class LibraryScanBackgroundService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<LibraryScanBackgroundService> _logger;
    private readonly LibraryScanState _scanState;
    private readonly HashSet<string> _attemptedFiles = new();
    /// <summary>Lo que quedaba al cancelar: no se importa solo, espera a que se pida otro escaneo.</summary>
    private readonly HashSet<string> _cancelledFiles = new();
    /// <summary>Un archivo tocado hace menos de esto puede estar copiándose todavía.</summary>
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(30);
    /// <summary>Tamaño y fecha con que se vio en la pasada anterior cada archivo que aún se estaba copiando.</summary>
    private Dictionary<string, (long Size, DateTime Written)> _unsettledFiles = new();

    public LibraryScanBackgroundService(IServiceProvider serviceProvider, ILogger<LibraryScanBackgroundService> logger, LibraryScanState scanState)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _scanState = scanState;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("LibraryScanBackgroundService is starting.");
        await MigrateLegacyOrphansAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            var requested = _scanState.TakeRequest();
            if (requested) _cancelledFiles.Clear();
            try
            {
                await PerformFullScanAsync(requested, stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred executing LibraryScanBackgroundService.");
                _scanState.IsScanning = false;
            }
            // Pedido a mano y sin nada nuevo que importar: también ha terminado
            if (requested) _scanState.IsScanning = false;

            // Descansar 5 minutos antes de volver a comprobar si hay archivos nuevos
            // (o uno, si quedó alguno a medio copiar)
            await _scanState.WaitForRequestAsync(TimeSpan.FromMinutes(_unsettledFiles.Count > 0 ? 1 : 5), stoppingToken);
        }
    }

    private async Task PerformFullScanAsync(bool requested, CancellationToken stoppingToken)
    {
        if (_scanState.Paused) return;

        string scanFolder;
        int batchSize;
        HashSet<string> processedSources;
        HashSet<string> processedAudios;
        Dictionary<string, DateTime> failedSources;

        // Fase 1: Leer configuración y estado actual de la BD
        using (var scope = _serviceProvider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            
            var setting = await dbContext.SystemSettings.FirstOrDefaultAsync(s => s.Key == "IncomingScanFolder", stoppingToken);
            if (setting == null || string.IsNullOrWhiteSpace(setting.Value))
            {
                _scanState.UnavailableFolders = [];
                return;
            }
            scanFolder = setting.Value;
            if (!FolderAccess.CanRead(scanFolder))
            {
                ReportUnavailable([scanFolder]);
                return;
            }

            var batchSizeSetting = await dbContext.SystemSettings.FirstOrDefaultAsync(s => s.Key == "ScanBatchSize", stoppingToken);
            batchSize = int.TryParse(batchSizeSetting?.Value, out int parsedSize) ? parsedSize : 100;

            var sourcesList = await dbContext.Books.Where(b => b.SourceFilePath != null).Select(b => b.SourceFilePath!).ToListAsync(stoppingToken);
            processedSources = new HashSet<string>(sourcesList);
            // También los duplicados ignorados y los EPUB que fallaron: no volver a leerlos en cada escaneo
            processedSources.UnionWith(await dbContext.ScannedSourceFiles.Select(f => f.Path).ToListAsync(stoppingToken));
            failedSources = await dbContext.ScannedSourceFiles.Where(f => f.Outcome == "Error").ToDictionaryAsync(f => f.Path, f => f.ScannedAt, stoppingToken);
            
            var audiosList = await dbContext.BookAudioTracks.Where(t => t.FilePath != null).Select(t => t.FilePath!).ToListAsync(stoppingToken);
            processedAudios = new HashSet<string>(audiosList);
        }

        // Fase 2: Escanear disco
        // Libros: EPUB y los formatos que aportan los plugins (.cbz, .cbr…); los importa el mismo escáner
        var formats = _serviceProvider.GetService<BookFormatRegistry>();
        string[] epubExtensions = new[] { ".epub" }.Concat(formats?.Extensions ?? []).Select(e => e.ToLowerInvariant()).Distinct().ToArray();
        string[] audioExtensions = { ".mp3", ".m4b", ".m4a", ".wav" };
        
        var unavailable = new List<string>();
        var rawFiles = FolderAccess.ListFiles(scanFolder, unavailable)
                                .Where(f => epubExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()) || audioExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                                .ToArray();

        ReportUnavailable(unavailable);

        // Un EPUB que falló se vuelve a intentar si el archivo ha cambiado desde entonces (p. ej. estaba a medio copiar)
        foreach (var file in rawFiles.Where(f => failedSources.TryGetValue(f, out var scannedAt) && ChangedSince(f, scannedAt)))
        {
            processedSources.Remove(file);
            _attemptedFiles.Remove(file);
        }

        var pendingFiles = rawFiles.Where(f => !processedSources.Contains(f) && !processedAudios.Contains(f) && !_attemptedFiles.Contains(f) && !_cancelledFiles.Contains(f)).ToArray();

        pendingFiles = WithoutUnsettled(pendingFiles);
        if (pendingFiles.Length == 0) return;

        // Con un escaneo pedido, una cancelación que llegue antes de empezar también vale; la de otra tarea, no
        if (!requested) _scanState.ClearCancel();
        _scanState.IsScanning = !_scanState.CancelRequested;
        _scanState.TotalFilesFound = pendingFiles.Length;
        _scanState.FilesProcessed = 0;

        _logger.LogInformation($"Iniciando procesamiento de {pendingFiles.Length} archivos en lotes de {batchSize}.");

        try
        {
            // Procesar en lotes creando un Scope nuevo por lote para no saturar el DbContext
            for (int i = 0; i < pendingFiles.Length; i += batchSize)
            {
                if (stoppingToken.IsCancellationRequested || _scanState.Paused || _scanState.CancelRequested) break;

                var batchFiles = pendingFiles.Skip(i).Take(batchSize).ToArray();
                await ProcessBatchFilesAsync(batchFiles, scanFolder, epubExtensions, audioExtensions, stoppingToken);
            }
        }
        finally
        {
            if (_scanState.CancelRequested) _cancelledFiles.UnionWith(pendingFiles.Where(f => !_attemptedFiles.Contains(f)));
            _scanState.IsScanning = false;
            _logger.LogInformation("Escaneo de biblioteca finalizado.");
        }

        if (!_scanState.Paused && !stoppingToken.IsCancellationRequested)
        {
            await ApplyPendingRestoreAsync(stoppingToken);
        }
    }

    private void ReportUnavailable(IReadOnlyList<string> folders)
    {
        // Se comprueba cada 5 minutos: solo se registra cuando cambia
        foreach (var folder in folders.Except(_scanState.UnavailableFolders))
            _logger.LogWarning("No se puede leer la carpeta de entrada {Folder}. Sus libros se conservan; se volverá a intentar.", folder);
        _scanState.UnavailableFolders = folders;
    }

    /// <summary>El archivo no se pudo leer ahora (disco desconectado, archivo en uso), que no es lo mismo que estar corrupto.</summary>
    private static bool IsTemporaryFailure(Exception ex, string file) =>
        !File.Exists(file) || (FolderAccess.IsAccessError(ex) && ex is not EndOfStreamException);

    private static bool ChangedSince(string path, DateTime scannedAtUtc)
    {
        // Una fecha futura no cuenta: se reintentaría en cada pasada
        var written = File.GetLastWriteTimeUtc(path);
        return written > scannedAtUtc && written <= DateTime.UtcNow;
    }

    /// <summary>
    /// Quita los archivos que parecen a medio copiar (escritos hace nada o que cambiaron desde la pasada anterior) y los
    /// que se llaman igual que uno de ellos: importar el EPUB se llevaría su audio incompleto. Se miran en la próxima pasada.
    /// </summary>
    private string[] WithoutUnsettled(string[] files)
    {
        var now = DateTime.UtcNow;
        var unsettled = new Dictionary<string, (long Size, DateTime Written)>();
        foreach (var file in files)
        {
            var info = new FileInfo(file);
            if (!info.Exists) continue;
            if (info.LinkTarget != null && info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo { Exists: true } target) info = target;
            var seen = (info.Length, info.LastWriteTimeUtc);
            bool recent = (now - info.LastWriteTimeUtc).Duration() < SettleTime;
            if (recent || (_unsettledFiles.TryGetValue(file, out var before) && before != seen)) unsettled[file] = seen;
        }
        _unsettledFiles = unsettled;
        if (unsettled.Count == 0) return files;

        _logger.LogInformation("{Count} archivos todavía se están copiando: se dejan para la próxima pasada", unsettled.Count);
        var names = unsettled.Keys.Select(f => Path.ChangeExtension(f, null)).ToHashSet();
        return files.Where(f => !names.Contains(Path.ChangeExtension(f, null)!)).ToArray();
    }

    private async Task ProcessBatchFilesAsync(string[] files, string scanFolder, string[] epubExtensions, string[] audioExtensions, CancellationToken stoppingToken)
    {
        using var scope = _serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var scannerService = scope.ServiceProvider.GetRequiredService<EpubScannerService>();
        var audioMatcher = scope.ServiceProvider.GetRequiredService<AudioMatchingService>();
        var mediaPackager = scope.ServiceProvider.GetRequiredService<MediaPackagerService>();

        var modeSetting = await dbContext.SystemSettings.FirstOrDefaultAsync(s => s.Key == "IngestionMode", stoppingToken);
        bool leaveInPlace = modeSetting?.Value == "LeaveInPlace";

        foreach (var file in files)
        {
            if (stoppingToken.IsCancellationRequested || _scanState.Paused || _scanState.CancelRequested) break;
            if (!FolderAccess.CanRead(scanFolder))
            {
                ReportUnavailable([scanFolder]);
                break;
            }
            _scanState.CurrentFile = Path.GetFileName(file);
            // Recordar el archivo durante la vida del proceso: duplicados y EPUB corruptos no se reintentan en bucle
            _attemptedFiles.Add(file);
            
            try
            {
                if (epubExtensions.Contains(Path.GetExtension(file).ToLowerInvariant()))
                {
                    var book = await scannerService.ScanEpubAsync(file, "GoogleBooks");
                    if (book.Id == 0)
                    {
                        dbContext.Books.Add(book);
                    }
                    await dbContext.SaveChangesAsync(stoppingToken);
                    await RecordScannedFileAsync(dbContext, file, book.ContentHash, book.Id, scannerService.LastScanOutcome, stoppingToken);
                }
                else if (audioExtensions.Contains(Path.GetExtension(file).ToLowerInvariant()))
                {
                    var bookId = await audioMatcher.TryMatchAudioToBookAsync(file, stoppingToken);
                    if (bookId.HasValue)
                    {
                        var book = await dbContext.Books.Include(b => b.AudioTracks).FirstOrDefaultAsync(b => b.Id == bookId.Value, stoppingToken);
                        if (book != null)
                        {
                            int nextTrack = book.AudioTracks.Any() ? book.AudioTracks.Max(t => t.TrackNumber) + 1 : 1;
                            string safeTitle = LibraryPathUtils.SafeFileName(book.Title, "audio");
                            string bookDir = Path.GetDirectoryName(string.IsNullOrEmpty(book.EpubFilePath) ? book.CoverImagePath : book.EpubFilePath) ?? scanFolder;
                            Directory.CreateDirectory(bookDir);
                            string newAudioPath = LibraryPathUtils.GetUniqueFilePath(bookDir, $"{safeTitle} track {nextTrack}.mp3");
                            string trackPath = file;

                            // FFmpeg escribe en un temporal que solo se renombra al terminar: si el servidor se reinicia a mitad
                            // de la conversión no queda una pista a medias con nombre definitivo ocupando espacio
                            string partialPath = newAudioPath + ".partial.mp3";
                            try
                            {
                                if (await mediaPackager.NormalizeAudioAsync(file, partialPath))
                                {
                                    File.Move(partialPath, newAudioPath);
                                    trackPath = newAudioPath;
                                    if (!leaveInPlace)
                                    {
                                        try { File.Delete(file); } catch (Exception ex) { _logger.LogWarning(ex, "No se pudo borrar el audio original {File}", file); }
                                    }
                                }
                                else
                                {
                                    // Sin conversión se conserva la extensión real (antes un .m4b acababa copiado con extensión .mp3)
                                    if (File.Exists(partialPath)) File.Delete(partialPath); // posible salida parcial de FFmpeg
                                    trackPath = LibraryPathUtils.GetUniqueFilePath(bookDir, $"{safeTitle} track {nextTrack}{Path.GetExtension(file)}");
                                    File.Copy(file, trackPath);
                                }
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "No se pudo copiar el audio {File}; se enlaza en su ubicación original", file);
                                trackPath = file;
                            }

                            book.AudioTracks.Add(new BookAudioTrack { FilePath = trackPath, TrackNumber = nextTrack, FileName = Path.GetFileName(file) });
                            await dbContext.SaveChangesAsync(stoppingToken);
                            // La pista apunta a la copia en la biblioteca, no al original: sin este registro, en modo torrent
                            // el original se volvía a importar (y copiar) tras cada reinicio del servidor
                            await RecordScannedFileAsync(dbContext, file, null, book.Id, "Audio", stoppingToken);
                        }
                    }
                    else
                    {
                        // Los huérfanos van a la biblioteca configurada (volumen persistente), no a /app dentro del contenedor
                        string orphansDir = await GetOrphansDirAsync(dbContext, stoppingToken);
                        Directory.CreateDirectory(orphansDir);
                        string fileName = Path.GetFileName(file);
                        string orphanPath = LibraryPathUtils.GetUniqueFilePath(orphansDir, fileName);

                        if (!leaveInPlace)
                        {
                            File.Move(file, orphanPath);
                        }
                        else
                        {
                            File.Copy(file, orphanPath);
                        }

                        var fileInfo = new FileInfo(orphanPath);
                        dbContext.UnmatchedAudioTracks.Add(new UnmatchedAudioTrack 
                        { 
                            OriginalFileName = fileName, 
                            PhysicalPath = orphanPath, 
                            FileSizeBytes = fileInfo.Length,
                            UploadedAt = DateTime.UtcNow
                        });
                        await dbContext.SaveChangesAsync(stoppingToken);
                        // En modo torrent el original sigue en la carpeta de entrada: registrarlo para no copiarlo otra vez
                        await RecordScannedFileAsync(dbContext, file, null, null, "AudioOrphan", stoppingToken);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error escaneando el archivo {File}", file);
                if (!File.Exists(file)) _attemptedFiles.Remove(file); // si vuelve su disco, se importa
                if (IsTemporaryFailure(ex, file)) dbContext.ChangeTracker.Clear();
                else if (epubExtensions.Contains(Path.GetExtension(file).ToLowerInvariant()))
                {
                    // Un EPUB corrupto no se reintenta en cada arranque
                    dbContext.ChangeTracker.Clear();
                    try { await RecordScannedFileAsync(dbContext, file, null, null, "Error", stoppingToken); }
                    catch (Exception recordEx) when (recordEx is not OperationCanceledException) { _logger.LogWarning(recordEx, "No se pudo anotar el fallo de {File}", file); }
                }
            }
            finally
            {
                _scanState.FilesProcessed++;
            }
        }
    }

    /// <summary>
    /// Tras vaciar la biblioteca, el estado del usuario (progreso, sin conexión, notas, universos) queda pendiente en
    /// un JSON y se reaplica después de cada pasada del escáner, a medida que van apareciendo sus libros.
    /// Se da por terminado cuando todos los libros y universos se han encontrado.
    /// </summary>
    private async Task ApplyPendingRestoreAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var report = await scope.ServiceProvider.GetRequiredService<BackupService>().ApplyPendingRestoreAsync(stoppingToken);
            if (report == null) return;

            _logger.LogInformation("Restauración pendiente: {Found} de {Total} libros encontrados, {Pending} universos sin completar",
                report.BooksInBackup - report.NotFound.Count, report.BooksInBackup, report.UniversesPending);

            if (report.Remaining.Books.Count == 0 && report.Remaining.Universes.Count == 0)
                _logger.LogInformation("Restauración pendiente completada.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "No se pudo aplicar la restauración pendiente");
        }
    }

    private static async Task RecordScannedFileAsync(AppDbContext dbContext, string path, string? hash, int? bookId, string outcome, CancellationToken stoppingToken)
    {
        var entry = await dbContext.ScannedSourceFiles.FirstOrDefaultAsync(f => f.Path == path, stoppingToken);
        if (entry == null) dbContext.ScannedSourceFiles.Add(entry = new ScannedSourceFile { Path = path });
        entry.ContentHash = hash;
        entry.BookId = bookId is > 0 ? bookId : null;
        entry.Outcome = outcome;
        entry.ScannedAt = DateTime.UtcNow;
        await dbContext.SaveChangesAsync(stoppingToken);
    }

    private static string LegacyOrphansDir => Path.Combine(Directory.GetCurrentDirectory(), "Library", "Orphans");

    private static async Task<string> GetOrphansDirAsync(AppDbContext dbContext, CancellationToken stoppingToken)
    {
        var libraryRoot = await dbContext.SystemSettings
            .Where(s => s.Key == "LibraryRootPath")
            .Select(s => s.Value)
            .FirstOrDefaultAsync(stoppingToken);
        if (string.IsNullOrWhiteSpace(libraryRoot)) libraryRoot = QuimeraReader.Application.Common.LibraryPathUtils.DefaultLibraryRoot;
        return Path.Combine(libraryRoot, "Orphans");
    }

    /// <summary>
    /// Versiones anteriores guardaban los huérfanos del escáner en /app/Library/Orphans (fuera de los volúmenes de Docker),
    /// donde se pierden al recrear el contenedor. Si todavía existen, se mueven a la biblioteca configurada.
    /// </summary>
    private async Task MigrateLegacyOrphansAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            string legacyDir = Path.GetFullPath(LegacyOrphansDir);
            string targetDir = Path.GetFullPath(await GetOrphansDirAsync(dbContext, stoppingToken));
            if (string.Equals(legacyDir, targetDir, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(legacyDir)) return;

            var legacyPrefix = legacyDir + Path.DirectorySeparatorChar;
            var legacyOrphans = (await dbContext.UnmatchedAudioTracks.ToListAsync(stoppingToken))
                .Where(o => o.PhysicalPath.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (legacyOrphans.Count == 0) return;

            Directory.CreateDirectory(targetDir);
            int moved = 0;
            foreach (var orphan in legacyOrphans)
            {
                if (!File.Exists(orphan.PhysicalPath)) continue;
                var newPath = LibraryPathUtils.GetUniqueFilePath(targetDir, Path.GetFileName(orphan.PhysicalPath));
                File.Move(orphan.PhysicalPath, newPath);
                orphan.PhysicalPath = newPath;
                moved++;
            }
            await dbContext.SaveChangesAsync(stoppingToken);
            _logger.LogInformation("Migrados {Count} audios huérfanos de {Legacy} a {Target}.", moved, legacyDir, targetDir);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error migrando audios huérfanos desde la ruta antigua.");
        }
    }
}
