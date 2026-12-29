using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using QuimeraReader.Application.Common;
using QuimeraReader.Application.Interfaces;
using QuimeraReader.Domain.Entities;

namespace QuimeraReader.Application.Books.Commands.DeleteBooks;

public class DeleteBooksCommandHandler : IRequestHandler<DeleteBooksCommand, Unit>
{
    private readonly IAppDbContext _dbContext;

    private readonly ILogger<DeleteBooksCommandHandler>? _logger;

    public DeleteBooksCommandHandler(IAppDbContext dbContext, ILogger<DeleteBooksCommandHandler>? logger = null)
    {
        _logger = logger;
        _dbContext = dbContext;
    }

    public async Task<Unit> Handle(DeleteBooksCommand request, CancellationToken cancellationToken)
    {
        if (request.Ids == null || request.Ids.Length == 0) return Unit.Value;

        var books = await _dbContext.Books
            .Include(b => b.AudioTracks)
            .Where(b => request.Ids.Contains(b.Id))
            .ToListAsync(cancellationToken);

        if (books.Any())
        {
            await DeleteBooksInternalAsync(books, cancellationToken);
        }

        return Unit.Value;
    }

    private async Task DeleteBooksInternalAsync(List<Book> books, CancellationToken cancellationToken)
    {
        var settings = await _dbContext.SystemSettings
            .Where(s => s.Key == "LibraryRootPath" || s.Key == "IncomingScanFolder" || s.Key == "IngestionMode")
            .ToDictionaryAsync(s => s.Key, s => s.Value, cancellationToken);
        var libraryRoot = settings.GetValueOrDefault("LibraryRootPath");
        if (string.IsNullOrWhiteSpace(libraryRoot)) libraryRoot = LibraryPathUtils.DefaultLibraryRoot;
        var incoming = settings.GetValueOrDefault("IncomingScanFolder");
        bool leaveInPlace = settings.GetValueOrDefault("IngestionMode") == "LeaveInPlace";

        // Todo lo que copia la app está en la biblioteca: lo de fuera son originales del usuario y no se toca
        bool CanDelete(string path)
        {
            if (!LibraryPathUtils.IsStrictlyUnder(path, libraryRoot)) return false;
            if (!leaveInPlace || string.IsNullOrWhiteSpace(incoming)) return true;
            // Una carpeta de entrada dentro de la biblioteca (o la misma) también guarda originales
            return LibraryPathUtils.IsStrictlyUnder(libraryRoot, incoming) || !LibraryPathUtils.IsStrictlyUnder(path, incoming);
        }

        var files = books
            .SelectMany(b => b.AudioTracks.Select(t => t.FilePath).Append(b.EpubFilePath).Append(b.CoverImagePath))
            .OfType<string>()
            .Where(p => p.Length > 0 && Path.IsPathRooted(p) && CanDelete(p))
            .Distinct()
            .ToList();

        _dbContext.Books.RemoveRange(books);
        await _dbContext.SaveChangesAsync(cancellationToken);

        await CleanupOrphansAsync(cancellationToken);

        // Los libros ya no están en la base de datos: lo que siga referenciado es de otro libro
        var usedByOthers = new HashSet<string>();
        foreach (var chunk in files.Chunk(500))
        {
            usedByOthers.UnionWith(await _dbContext.Books.Where(b => chunk.Contains(b.EpubFilePath)).Select(b => b.EpubFilePath).ToListAsync(cancellationToken));
            usedByOthers.UnionWith(await _dbContext.Books.Where(b => b.CoverImagePath != null && chunk.Contains(b.CoverImagePath)).Select(b => b.CoverImagePath!).ToListAsync(cancellationToken));
            usedByOthers.UnionWith(await _dbContext.BookAudioTracks.Where(t => chunk.Contains(t.FilePath)).Select(t => t.FilePath).ToListAsync(cancellationToken));
        }

        foreach (var file in files.Where(f => !usedByOthers.Contains(f)))
        {
            TryDelete(file);
        }

        // Carpetas del libro, la saga y el autor: solo si quedaron vacías (así nunca se lleva lo de otro libro)
        foreach (var file in files)
        {
            var dir = Path.GetDirectoryName(file);
            for (int level = 0; level < 3 && dir != null && CanDelete(dir); level++, dir = Path.GetDirectoryName(dir))
            {
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    if (Directory.EnumerateFileSystemEntries(dir).Any()) break;
                    Directory.Delete(dir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger?.LogWarning(ex, "No se pudo borrar la carpeta {Folder}", dir);
                    break;
                }
            }
        }
    }

    private void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger?.LogWarning(ex, "No se pudo borrar {File}", path); }
    }

    private async Task CleanupOrphansAsync(CancellationToken cancellationToken)
    {
        var orphanedAuthors = await _dbContext.Authors.Where(a => !a.Books.Any()).ToListAsync(cancellationToken);
        if (orphanedAuthors.Any()) _dbContext.Authors.RemoveRange(orphanedAuthors);

        var orphanedCategories = await _dbContext.Categories.Where(c => !c.Books.Any()).ToListAsync(cancellationToken);
        if (orphanedCategories.Any()) _dbContext.Categories.RemoveRange(orphanedCategories);

        var orphanedSeries = await _dbContext.Series.Where(s => !s.Books.Any()).ToListAsync(cancellationToken);
        if (orphanedSeries.Any()) _dbContext.Series.RemoveRange(orphanedSeries);

        await _dbContext.SaveChangesAsync(cancellationToken);

        var orphanedUniverses = await _dbContext.Universes.Where(u => !u.Series.Any() && !u.Books.Any()).ToListAsync(cancellationToken);
        if (orphanedUniverses.Any()) _dbContext.Universes.RemoveRange(orphanedUniverses);

        await _dbContext.SaveChangesAsync(cancellationToken);
    }
}
