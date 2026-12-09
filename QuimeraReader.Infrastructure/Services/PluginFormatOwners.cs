using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Infrastructure;

namespace QuimeraReader.Infrastructure.Services;

/// <summary>El plugin que atendía una extensión: su id, el nombre que ve el usuario y el formato ("comic").</summary>
public sealed record PluginFormatOwner(string PluginId, string PluginName, string FormatId);

/// <summary>
/// Recuerda en SystemSettings qué plugin atendía cada extensión. Se actualiza en cada arranque con los plugins activos
/// y nunca olvida: si se desactiva o se desinstala el de cómics, sus libros siguen en la biblioteca y las apps pueden
/// decir «necesita el plugin Cómics y manga» en vez de intentar abrirlos como EPUB.
/// </summary>
public static class PluginFormatOwners
{
    public const string SettingKey = "Plugins_FormatOwners";

    public static async Task<Dictionary<string, PluginFormatOwner>> LoadAsync(AppDbContext db, CancellationToken cancellationToken = default)
    {
        var json = await db.SystemSettings.AsNoTracking().Where(s => s.Key == SettingKey).Select(s => s.Value).FirstOrDefaultAsync(cancellationToken);
        var owners = new Dictionary<string, PluginFormatOwner>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)) return owners;
        try
        {
            foreach (var (ext, owner) in JsonSerializer.Deserialize<Dictionary<string, PluginFormatOwner>>(json) ?? [])
                owners[ext] = owner;
        }
        catch (JsonException)
        {
            // Un valor estropeado no impide arrancar: se rehace con los plugins de este arranque
        }
        return owners;
    }

    /// <summary>Añade o actualiza los dueños actuales (los de plugins activos ganan) y guarda el resultado.</summary>
    public static async Task<IReadOnlyDictionary<string, PluginFormatOwner>> MergeAsync(AppDbContext db,
        IReadOnlyDictionary<string, PluginFormatOwner> current, CancellationToken cancellationToken = default)
    {
        var owners = await LoadAsync(db, cancellationToken);
        var changed = false;
        foreach (var (ext, owner) in current)
        {
            if (owners.TryGetValue(ext, out var old) && old == owner) continue;
            owners[ext] = owner;
            changed = true;
        }
        if (changed)
        {
            var json = JsonSerializer.Serialize(owners);
            var setting = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == SettingKey, cancellationToken);
            if (setting == null) db.SystemSettings.Add(new SystemSetting { Key = SettingKey, Value = json });
            else setting.Value = json;
            await db.SaveChangesAsync(cancellationToken);
        }
        return owners;
    }
}
