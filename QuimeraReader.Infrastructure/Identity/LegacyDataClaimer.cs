using Microsoft.EntityFrameworkCore;
using QuimeraReader.Domain.Entities;

namespace QuimeraReader.Infrastructure.Identity;

/// <summary>
/// Asigna al primer administrador lo que había antes de los usuarios: el progreso guardado en las columnas
/// heredadas de <see cref="Book"/> y las anotaciones sin dueño. Es idempotente: solo crea las filas que faltan y
/// solo toca anotaciones con UserId null, así que se puede ejecutar en cada arranque sin duplicar nada.
/// </summary>
public static class LegacyDataClaimer
{
    public const string ClaimedSettingKey = "Users_LegacyDataClaimedBy";

    public sealed record Result(int StatesCreated, int AnnotationsClaimed);

    public static async Task<Result> ClaimAsync(AppDbContext db, int adminUserId, CancellationToken cancellationToken = default)
    {
        var legacy = await db.Books.AsNoTracking()
            .Where(b => (b.ReadingStatus != null && b.ReadingStatus != "Unread") || b.IsAvailableOffline || b.LastReadAt != null
                        || b.PercentageCompleted > 0 || b.CurrentAudioPosition > 0 || b.CurrentEpubCfi != null || b.IsReadInHardcover)
            .Where(b => !b.UserStates.Any(s => s.UserId == adminUserId))
            .Select(b => new UserBookState
            {
                UserId = adminUserId,
                BookId = b.Id,
                ReadingStatus = b.ReadingStatus,
                LastReadAt = b.LastReadAt,
                CurrentEpubCfi = b.CurrentEpubCfi,
                CurrentAudioPosition = b.CurrentAudioPosition,
                CurrentAudioTrackNumber = b.CurrentAudioTrackNumber,
                PercentageCompleted = b.PercentageCompleted,
                IsAvailableOffline = b.IsAvailableOffline,
                IsReadInHardcover = b.IsReadInHardcover
            })
            .ToListAsync(cancellationToken);
        db.UserBookStates.AddRange(legacy);

        var orphanNotes = await db.BookAnnotations.Where(a => a.UserId == null).ToListAsync(cancellationToken);
        foreach (var note in orphanNotes) note.UserId = adminUserId;

        var marker = await db.SystemSettings.FindAsync(new object[] { ClaimedSettingKey }, cancellationToken);
        if (marker == null) db.SystemSettings.Add(new SystemSetting { Key = ClaimedSettingKey, Value = adminUserId.ToString() });

        await db.SaveChangesAsync(cancellationToken);
        return new Result(legacy.Count, orphanNotes.Count);
    }

    /// <summary>Primer administrador (el de Id más bajo), o null si aún no hay ninguno.</summary>
    public static async Task<int?> FirstAdminIdAsync(AppDbContext db, CancellationToken cancellationToken = default)
    {
        var roleId = await db.Roles.Where(r => r.Name == AppRoles.Admin).Select(r => (int?)r.Id).FirstOrDefaultAsync(cancellationToken);
        if (roleId == null) return null;
        return await db.UserRoles.Where(ur => ur.RoleId == roleId).OrderBy(ur => ur.UserId).Select(ur => (int?)ur.UserId).FirstOrDefaultAsync(cancellationToken);
    }
}
