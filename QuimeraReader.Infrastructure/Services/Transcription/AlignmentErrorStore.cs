using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.Domain.Entities;

namespace QuimeraReader.Infrastructure.Services.Transcription;

public sealed record AlignmentError(string Code, string Message);

/// <summary>Por qué falló la última alineación de cada libro. Va en SystemSettings, una fila por libro, y no sale por GET api/settings.</summary>
public static class AlignmentErrorStore
{
    public const string KeyPrefix = "alignment-error:";

    public static string KeyOf(int bookId) => KeyPrefix + bookId;

    /// <summary>Anota (o borra, con null) el error. Lo guarda el SaveChanges de quien llama, junto con el estado del libro.</summary>
    public static async Task SetAsync(AppDbContext db, int bookId, AlignmentError? error, CancellationToken cancellationToken = default)
    {
        var key = KeyOf(bookId);
        var row = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == key, cancellationToken);
        if (error == null)
        {
            if (row != null) db.SystemSettings.Remove(row);
            return;
        }
        var value = JsonSerializer.Serialize(error);
        if (row != null) row.Value = value;
        else db.SystemSettings.Add(new SystemSetting { Key = key, Value = value });
    }

    public static AlignmentError? Parse(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        try { return JsonSerializer.Deserialize<AlignmentError>(value); }
        catch (JsonException) { return null; }
    }
}
