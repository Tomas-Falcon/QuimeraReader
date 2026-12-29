using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.Application.Common;
using QuimeraReader.Domain.Entities;

namespace QuimeraReader.Infrastructure.Services;

/// <summary>
/// Une libros repetidos en uno solo sin perder nada de lo que hizo el usuario:
/// - mismo hash de archivo (el mismo EPUB importado dos veces);
/// - libros sin archivo que tienen una copia con archivo con el mismo título y primer autor.
/// El que se queda recibe estado, progreso, sin conexión, notas, audio, saga y universo de los que se borran.
/// Los archivos en disco no se tocan.
/// </summary>
public static class BookDeduplicator
{
    public class Report
    {
        public bool Applied { get; set; }
        public bool DeleteOrphans { get; set; }
        public int TotalBooks { get; set; }
        public int BooksWithHash { get; set; }
        public int HashGroups { get; set; }
        public int HashDuplicates { get; set; }
        public int MissingMergedIntoCopy { get; set; }
        /// <summary>Sin archivo, sin copia y sin nada del usuario: se borran solo con deleteOrphans.</summary>
        public int MissingOrphans { get; set; }
        public int OrphansDeleted { get; set; }
        /// <summary>Por qué no se borran los libros sin archivo aunque se pida (la biblioteca parece no estar montada).</summary>
        public string? OrphanDeletionBlocked { get; set; }
        /// <summary>Sin archivo ni copia pero con progreso, notas, audio o sin conexión: se conservan.</summary>
        public List<string> MissingKeptWithUserData { get; set; } = new();
        public int TransferredUserData { get; set; }
        public int Deleted { get; set; }
    }

    /// <summary>Con más libros que esto sin archivo, lo probable es un disco sin montar y no libros perdidos.</summary>
    private const double MaxMissingShare = 0.2;

    private class Row
    {
        public int Id { get; set; }
        public string Title { get; set; } = "";
        public string EpubFilePath { get; set; } = "";
        public string? ContentHash { get; set; }
        public string? ReadingStatus { get; set; }
        public DateTime? LastReadAt { get; set; }
        public double? PercentageCompleted { get; set; }
        public double? CurrentAudioPosition { get; set; }
        public bool IsAvailableOffline { get; set; }
        public string Author { get; set; } = "";
        public bool Present { get; set; }
        public bool HasNotes { get; set; }
        public bool HasAudio { get; set; }
        /// <summary>Algún usuario tiene estado (progreso, estado de lectura, sin conexión, sesiones de lectura) en este libro.</summary>
        public bool HasUserState { get; set; }

        /// <summary>Saga, tomo o edición puestos a mano.</summary>
        public bool HasCorrections { get; set; }

        public bool HasUserData => HasUserState || HasCorrections || IsAvailableOffline || HasNotes || HasAudio || LastReadAt != null
                                   || (PercentageCompleted ?? 0) > 0 || (CurrentAudioPosition ?? 0) > 0
                                   || (!string.IsNullOrEmpty(ReadingStatus) && ReadingStatus != "Unread");

        public int Score => (Present ? 1000 : 0) + (HasNotes ? 100 : 0) + (HasAudio ? 50 : 0) + (HasUserData ? 10 : 0);
    }

    /// <summary>Con el disco desconectado todos sus libros parecen perdidos, y aquí se borrarían.</summary>
    private static async Task<string?> FindUnavailableFolderAsync(AppDbContext db, string? libraryRoot, List<Row> rows, CancellationToken cancellationToken)
    {
        var missing = rows.Where(r => !r.Present && !string.IsNullOrEmpty(r.EpubFilePath)).ToList();
        if (missing.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(libraryRoot) && FolderAccess.IsMissingOrEmpty(libraryRoot)) return libraryRoot;

        var incoming = await db.SystemSettings.Where(s => s.Key == "IncomingScanFolder").Select(s => s.Value).FirstOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(incoming) || !FolderAccess.IsMissingOrEmpty(incoming)) return null;
        static string Slashes(string path) => path.Replace('\\', '/').TrimEnd('/') + "/";
        return missing.Any(r => Slashes(r.EpubFilePath).StartsWith(Slashes(incoming), StringComparison.OrdinalIgnoreCase)) ? incoming : null;
    }

    public static async Task<Report> RunAsync(AppDbContext db, string? libraryRoot, bool apply, bool deleteOrphans, CancellationToken cancellationToken = default)
    {
        var report = new Report { Applied = apply, DeleteOrphans = deleteOrphans };

        var rows = await db.Books.AsNoTracking()
            .Select(b => new Row
            {
                Id = b.Id, Title = b.Title, EpubFilePath = b.EpubFilePath, ContentHash = b.ContentHash,
                ReadingStatus = b.ReadingStatus, LastReadAt = b.LastReadAt, PercentageCompleted = b.PercentageCompleted,
                CurrentAudioPosition = b.CurrentAudioPosition, IsAvailableOffline = b.IsAvailableOffline,
                HasCorrections = b.SeriesEditedByUser || b.GroupedInVolume != null || b.EditionGroup != null
            })
            .ToListAsync(cancellationToken);
        report.TotalBooks = rows.Count;

        var authors = (await db.BookAuthors.AsNoTracking().Select(ba => new { ba.BookId, ba.Author.Name }).ToListAsync(cancellationToken))
            .GroupBy(x => x.BookId).ToDictionary(g => g.Key, g => g.Min(x => x.Name) ?? "");
        var withNotes = (await db.BookAnnotations.AsNoTracking().Select(a => a.BookId).Distinct().ToListAsync(cancellationToken)).ToHashSet();
        var withAudio = (await db.BookAudioTracks.AsNoTracking().Select(t => t.BookId).Distinct().ToListAsync(cancellationToken)).ToHashSet();
        var withState = (await db.UserBookStates.AsNoTracking().Select(s => s.BookId).Distinct().ToListAsync(cancellationToken)).ToHashSet();
        withState.UnionWith(await db.ReadingSessions.AsNoTracking().Select(s => s.BookId).Distinct().ToListAsync(cancellationToken));

        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            row.Author = authors.GetValueOrDefault(row.Id) ?? "";
            row.HasNotes = withNotes.Contains(row.Id);
            row.HasUserState = withState.Contains(row.Id);
            row.HasAudio = withAudio.Contains(row.Id);
            row.Present = LibraryPathResolver.Resolve(row.EpubFilePath, libraryRoot) != null;
        }
        var unavailableFolder = await FindUnavailableFolderAsync(db, libraryRoot, rows, cancellationToken);
        report.BooksWithHash = rows.Count(r => r.ContentHash != null);

        // keeper -> libros que se funden en él
        var merges = new Dictionary<int, List<int>>();
        var removed = new HashSet<int>();

        foreach (var group in rows.Where(r => r.ContentHash != null).GroupBy(r => r.ContentHash!).Where(g => g.Count() > 1))
        {
            report.HashGroups++;
            var ordered = group.OrderByDescending(r => r.Score).ThenBy(r => r.Id).ToList();
            foreach (var dup in ordered.Skip(1))
            {
                AddMerge(merges, ordered[0].Id, dup.Id);
                removed.Add(dup.Id);
                report.HashDuplicates++;
            }
        }

        static string Key(Row r) => TextNormalizer.Fold(r.Title) + "|" + TextNormalizer.Fold(r.Author);
        var presentByKey = rows.Where(r => r.Present && !removed.Contains(r.Id))
            .GroupBy(Key).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.Score).ThenBy(r => r.Id).First());

        if (unavailableFolder != null) presentByKey.Clear();

        var orphans = new List<int>();
        foreach (var row in rows.Where(r => !r.Present && !removed.Contains(r.Id)))
        {
            if (presentByKey.TryGetValue(Key(row), out var keeper))
            {
                AddMerge(merges, keeper.Id, row.Id);
                removed.Add(row.Id);
                report.MissingMergedIntoCopy++;
            }
            else if (row.HasUserData)
            {
                report.MissingKeptWithUserData.Add($"{row.Id} | {row.Title} | {row.Author}");
            }
            else
            {
                orphans.Add(row.Id);
                report.MissingOrphans++;
            }
        }

        var rowsById = rows.ToDictionary(r => r.Id);
        report.TransferredUserData = merges.Values.SelectMany(v => v).Count(id => rowsById[id].HasUserData);

        int missing = rows.Count(r => !r.Present);
        if (!string.IsNullOrWhiteSpace(libraryRoot) && !Directory.Exists(libraryRoot))
            report.OrphanDeletionBlocked = $"La carpeta de la biblioteca \"{libraryRoot}\" no existe: no se borra ningún libro.";
        else if (unavailableFolder != null)
            report.OrphanDeletionBlocked = FolderAccess.Explain(unavailableFolder);
        else if (missing > rows.Count * MaxMissingShare)
            report.OrphanDeletionBlocked = $"Faltan los archivos de {missing} de {rows.Count} libros: parece un disco sin montar, así que no se borra ninguno.";

        if (!apply) return report;

        foreach (var chunk in merges.Chunk(100))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var (keeperId, dupIds) in chunk)
            {
                await MergeAsync(db, keeperId, dupIds, cancellationToken);
                report.Deleted += dupIds.Count;
            }
            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }

        if (deleteOrphans && report.OrphanDeletionBlocked == null)
        {
            foreach (var chunk in orphans.Chunk(500))
            {
                var books = await db.Books.Where(b => chunk.Contains(b.Id)).ToListAsync(cancellationToken);
                db.Books.RemoveRange(books);
                await db.SaveChangesAsync(cancellationToken);
                db.ChangeTracker.Clear();
                report.OrphansDeleted += books.Count;
            }
        }

        return report;
    }

    private static void AddMerge(Dictionary<int, List<int>> merges, int keeperId, int dupId)
    {
        if (!merges.TryGetValue(keeperId, out var list)) merges[keeperId] = list = new List<int>();
        list.Add(dupId);
    }

    /// <summary>Pasa al libro que se queda todo lo del usuario que tengan los duplicados y los borra.</summary>
    public static async Task MergeAsync(AppDbContext db, int keeperId, IReadOnlyCollection<int> dupIds, CancellationToken cancellationToken = default)
    {
        var keeper = await db.Books.Include(b => b.AudioTracks).Include(b => b.SyncMap).FirstAsync(b => b.Id == keeperId, cancellationToken);
        var dups = await db.Books.Include(b => b.AudioTracks).Include(b => b.Annotations).Include(b => b.SyncMap)
            .Where(b => dupIds.Contains(b.Id)).OrderByDescending(b => b.LastReadAt).ToListAsync(cancellationToken);

        foreach (var dup in dups)
        {
            // El progreso más reciente gana (misma regla que la sincronización)
            if (dup.LastReadAt != null && (keeper.LastReadAt == null || dup.LastReadAt > keeper.LastReadAt))
            {
                keeper.LastReadAt = dup.LastReadAt;
                keeper.CurrentEpubCfi = dup.CurrentEpubCfi ?? keeper.CurrentEpubCfi;
                keeper.PercentageCompleted = dup.PercentageCompleted ?? keeper.PercentageCompleted;
                keeper.CurrentAudioPosition = dup.CurrentAudioPosition ?? keeper.CurrentAudioPosition;
                keeper.CurrentAudioTrackNumber = dup.CurrentAudioTrackNumber ?? keeper.CurrentAudioTrackNumber;
            }
            if ((string.IsNullOrEmpty(keeper.ReadingStatus) || keeper.ReadingStatus == "Unread") && !string.IsNullOrEmpty(dup.ReadingStatus))
                keeper.ReadingStatus = dup.ReadingStatus;
            keeper.IsAvailableOffline |= dup.IsAvailableOffline;
            keeper.IsReadInHardcover |= dup.IsReadInHardcover;
            if (dup.SeriesEditedByUser && !keeper.SeriesEditedByUser)
            {
                // La saga puesta a mano (o quitada a mano) gana a la que leyó el escáner
                (keeper.SeriesId, keeper.SeriesVolume, keeper.SeriesNumberUnit) = (dup.SeriesId, dup.SeriesVolume, dup.SeriesNumberUnit);
                keeper.GroupedInVolume = dup.GroupedInVolume;
                keeper.SeriesEditedByUser = true;
            }
            else if (!keeper.SeriesEditedByUser)
            {
                keeper.SeriesId ??= dup.SeriesId;
                if (keeper.SeriesVolume == null) (keeper.SeriesVolume, keeper.SeriesNumberUnit) = (dup.SeriesVolume, dup.SeriesNumberUnit);
            }
            if (keeper.SeriesId == dup.SeriesId && keeper.SeriesNumberUnit is "chapter" or "issue") keeper.GroupedInVolume ??= dup.GroupedInVolume;
            await EditionGroups.JoinAsync(db, keeper, dup.EditionGroup, cancellationToken);
            foreach (var series in await db.Series.Where(s => s.CoverBookId == dup.Id).ToListAsync(cancellationToken)) series.CoverBookId = keeper.Id;
            keeper.UniverseId ??= dup.UniverseId;
            keeper.ContentHash ??= dup.ContentHash;
            if (string.IsNullOrEmpty(keeper.CoverImagePath)) keeper.CoverImagePath = dup.CoverImagePath;

            foreach (var note in dup.Annotations.ToList()) note.BookId = keeper.Id;
            await MergeUserStatesAsync(db, dup.Id, keeper.Id, cancellationToken);

            if (dup.AudioTracks.Count > 0)
            {
                int next = keeper.AudioTracks.Count == 0 ? 1 : keeper.AudioTracks.Max(t => t.TrackNumber) + 1;
                foreach (var track in dup.AudioTracks.OrderBy(t => t.TrackNumber).ToList())
                {
                    if (keeper.AudioTracks.Any(t => t.FilePath == track.FilePath)) continue;
                    track.BookId = keeper.Id;
                    track.TrackNumber = next++;
                }
            }

            if (keeper.SyncMap == null && dup.SyncMap != null) dup.SyncMap.BookId = keeper.Id;

            await db.ReadingSessions.Where(s => s.BookId == dup.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.BookId, keeper.Id), cancellationToken);
            await db.ScannedSourceFiles.Where(f => f.BookId == dup.Id).ExecuteUpdateAsync(s => s.SetProperty(f => f.BookId, keeper.Id), cancellationToken);
        }

        // Las notas y pistas ya movidas no deben borrarse en cascada con el duplicado
        await db.SaveChangesAsync(cancellationToken);
        db.Books.RemoveRange(dups);
    }

    /// <summary>
    /// Pasa el estado de cada usuario del duplicado al libro que se queda. Si el usuario ya tenía estado en ese libro,
    /// se combinan con la misma regla que la sincronización: el progreso más reciente gana.
    /// </summary>
    private static async Task MergeUserStatesAsync(AppDbContext db, int dupId, int keeperId, CancellationToken cancellationToken)
    {
        var dupStates = await db.UserBookStates.Where(s => s.BookId == dupId).ToListAsync(cancellationToken);
        foreach (var dupState in dupStates)
        {
            var target = db.UserBookStates.Local.FirstOrDefault(s => s.UserId == dupState.UserId && s.BookId == keeperId)
                         ?? await db.UserBookStates.FirstOrDefaultAsync(s => s.UserId == dupState.UserId && s.BookId == keeperId, cancellationToken);
            if (target == null)
            {
                target = new UserBookState { UserId = dupState.UserId, BookId = keeperId };
                db.UserBookStates.Add(target);
            }

            if (dupState.LastReadAt != null && (target.LastReadAt == null || dupState.LastReadAt > target.LastReadAt))
            {
                target.LastReadAt = dupState.LastReadAt;
                target.CurrentEpubCfi = dupState.CurrentEpubCfi ?? target.CurrentEpubCfi;
                target.PercentageCompleted = dupState.PercentageCompleted ?? target.PercentageCompleted;
                target.CurrentAudioPosition = dupState.CurrentAudioPosition ?? target.CurrentAudioPosition;
                target.CurrentAudioTrackNumber = dupState.CurrentAudioTrackNumber ?? target.CurrentAudioTrackNumber;
            }
            else if (target.LastReadAt == null && target.CurrentEpubCfi == null)
            {
                target.CurrentEpubCfi = dupState.CurrentEpubCfi;
                target.PercentageCompleted ??= dupState.PercentageCompleted;
                target.CurrentAudioPosition ??= dupState.CurrentAudioPosition;
                target.CurrentAudioTrackNumber ??= dupState.CurrentAudioTrackNumber;
            }
            if ((string.IsNullOrEmpty(target.ReadingStatus) || target.ReadingStatus == "Unread") && !string.IsNullOrEmpty(dupState.ReadingStatus))
                target.ReadingStatus = dupState.ReadingStatus;
            target.IsAvailableOffline |= dupState.IsAvailableOffline;
            target.IsReadInHardcover |= dupState.IsReadInHardcover;

            db.UserBookStates.Remove(dupState);
        }
    }
}
