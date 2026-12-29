using Android.Content;
using Android.Provider;
using QuimeraReader.Shared;
using QuimeraReader.Shared.Services;
using Uri = Android.Net.Uri;

namespace QuimeraReader.Mobile.Platforms.Android;

/// <summary>Copia al buzón lo que otra app comparte; el panel de subidas sigue desde ahí.</summary>
internal static class SharedIntents
{
    private const int MaxFiles = 100;

    public static void Receive(Context context, Intent intent)
    {
        var uris = Uris(intent).Where(u => IsForeignContent(context, u)).DistinctBy(u => u.ToString()).Take(MaxFiles).ToList();
        if (uris.Count == 0 || context.ContentResolver is not { } resolver) return;
        if (IPlatformApplication.Current?.Services.GetService<SharedFileInbox>() is not { } inbox) return;

        // El permiso de lectura dura lo que la actividad: se copia ya, sin esperar a la sesión
        _ = Task.Run(async () =>
        {
            foreach (var uri in uris)
            {
                var (name, size) = Describe(resolver, uri);
                string? type = null;
                try { type = resolver.GetType(uri); } catch (Exception ex) { ClientLog.Swallowed(ex, "Leer el tipo de un archivo compartido"); }
                await inbox.AddAsync(name, type ?? intent.Type, size, () => resolver.OpenInputStream(uri));
            }
        });
    }

    private static IEnumerable<Uri> Uris(Intent intent)
    {
        try
        {
#pragma warning disable CA1422, CS0618 // Las variantes con tipo son de Android 13
            return intent.Action switch
            {
                Intent.ActionView when intent.Data is { } data => [data],
                Intent.ActionSend when intent.GetParcelableExtra(Intent.ExtraStream) is Uri uri => [uri],
                Intent.ActionSendMultiple => intent.GetParcelableArrayListExtra(Intent.ExtraStream)?.OfType<Uri>().ToList() ?? [],
                _ => [],
            };
#pragma warning restore CA1422, CS0618
        }
        catch (Exception ex)
        {
            ClientLog.Swallowed(ex, "Leer lo que comparte otra app");
            return [];
        }
    }

    // Un file:// o nuestro propio FileProvider harían que la app subiera sus archivos privados (la sesión, la base de datos)
    private static bool IsForeignContent(Context context, Uri uri) =>
        uri.Scheme == ContentResolver.SchemeContent && uri.Authority is { } authority
        && !authority[(authority.LastIndexOf('@') + 1)..].StartsWith(context.PackageName!, StringComparison.OrdinalIgnoreCase);

    private static (string? Name, long? Size) Describe(ContentResolver resolver, Uri uri)
    {
        try
        {
            using var cursor = resolver.Query(uri, [IOpenableColumns.DisplayName, IOpenableColumns.Size], null, null, null);
            if (cursor?.MoveToFirst() == true)
            {
                var name = cursor.GetColumnIndex(IOpenableColumns.DisplayName);
                var size = cursor.GetColumnIndex(IOpenableColumns.Size);
                return (name >= 0 && !cursor.IsNull(name) ? cursor.GetString(name) : uri.LastPathSegment,
                    size >= 0 && !cursor.IsNull(size) ? cursor.GetLong(size) : null);
            }
        }
        catch (Exception ex) { ClientLog.Swallowed(ex, "Leer el nombre de un archivo compartido"); }
        return (uri.LastPathSegment, null);
    }
}
