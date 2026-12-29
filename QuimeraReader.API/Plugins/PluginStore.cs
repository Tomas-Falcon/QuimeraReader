using System.IO.Compression;
using System.Text.Json;
using QuimeraReader.Plugins;

namespace QuimeraReader.API.Plugins;

/// <summary>
/// Cambios de plugins hechos desde Ajustes que se aplican en el siguiente arranque (un plugin cargado no se descarga en
/// caliente):
/// <list type="bullet">
/// <item><b>Desactivados</b>: lista de ids en SystemSettings (<see cref="DisabledSettingKey"/>). Vale también para los
/// incluidos. Sus ajustes (p. ej. claves de API) se conservan.</item>
/// <item><b>Instalar o actualizar</b>: el .zip se valida y se descomprime en <c>.staging/&lt;id&gt;</c>; al arrancar sustituye
/// a la carpeta de ese plugin.</item>
/// <item><b>Desinstalar</b>: una marca en <c>.remove/&lt;id&gt;</c>; al arrancar se borra su carpeta.</item>
/// </list>
/// </summary>
public static class PluginStore
{
    public const string DisabledSettingKey = "Plugins_Disabled";
    public const string StagingFolder = ".staging";
    public const string RemoveFolder = ".remove";
    /// <summary>Tamaño máximo de un paquete de plugin.</summary>
    public const long MaxPackageBytes = 64L * 1024 * 1024;
    private const long MaxUnpackedBytes = 256L * 1024 * 1024;
    private const int MaxFiles = 5000;
    private const long MaxManifestBytes = 64 * 1024;
    // Un id nunca empieza por punto: estas carpetas no se confunden con la de un plugin
    private const string TempPrefix = ".tmp-";
    private const string OldPrefix = ".old-";

    // ---- Desactivados ----

    public static HashSet<string> ParseDisabled(string? json)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)) return set;
        try
        {
            foreach (var id in JsonSerializer.Deserialize<List<string>>(json) ?? []) if (!string.IsNullOrWhiteSpace(id)) set.Add(id.Trim());
        }
        catch (JsonException) { }
        return set;
    }

    public static string SerializeDisabled(IEnumerable<string> ids) =>
        JsonSerializer.Serialize(ids.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList());

    internal static HashSet<string> ReadDisabled(string dbPath) => ParseDisabled(PluginLoader.ReadSetting(dbPath, DisabledSettingKey));

    // ---- Pendientes ----

    /// <summary>Lo que hay pendiente para el siguiente arranque.</summary>
    public sealed record PendingPlugin(string Id, string Action, string? Name = null, string? Version = null);

    public static IReadOnlyList<PendingPlugin> ListPending(string directory)
    {
        var pending = new List<PendingPlugin>();
        var staging = Path.Combine(directory, StagingFolder);
        if (Directory.Exists(staging))
        {
            foreach (var folder in Directory.GetDirectories(staging))
            {
                if (Path.GetFileName(folder).StartsWith(TempPrefix)) continue; // a medio descomprimir
                var manifest = TryManifest(folder);
                if (manifest != null) pending.Add(new PendingPlugin(manifest.Id, "install", manifest.Name, manifest.Version));
            }
        }
        var remove = Path.Combine(directory, RemoveFolder);
        if (Directory.Exists(remove))
        {
            foreach (var marker in Directory.GetFiles(remove))
                pending.Add(new PendingPlugin(MarkerId(marker), "remove"));
        }
        return pending;
    }

    /// <summary>
    /// Aplica lo pendiente antes de cargar los plugins: borra los desinstalados y pone los paquetes nuevos en su sitio.
    /// Devuelve lo que hizo, para el log de arranque. Un fallo deja lo pendiente para el siguiente intento.
    /// </summary>
    public static IReadOnlyList<string> ApplyPending(string directory)
    {
        var done = new List<string>();
        if (!Directory.Exists(directory)) return done;
        foreach (var leftover in Directory.GetDirectories(directory, OldPrefix + "*")) TryDelete(leftover);

        var remove = Path.Combine(directory, RemoveFolder);
        if (Directory.Exists(remove))
        {
            foreach (var marker in Directory.GetFiles(remove))
            {
                var id = MarkerId(marker);
                try
                {
                    foreach (var folder in FoldersOf(directory, id)) Directory.Delete(folder, recursive: true);
                    File.Delete(marker);
                    done.Add($"desinstalado {id}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    done.Add($"no se pudo desinstalar {id}: {ex.Message}");
                }
            }
        }

        var staging = Path.Combine(directory, StagingFolder);
        if (Directory.Exists(staging))
        {
            foreach (var folder in Directory.GetDirectories(staging))
            {
                var manifest = TryManifest(folder);
                if (manifest == null || Path.GetFileName(folder).StartsWith(TempPrefix)) { TryDelete(folder); continue; }
                // La versión anterior se aparta y solo se borra con la nueva en su sitio: si algo falla, vuelve
                var moved = new List<(string From, string To)>();
                try
                {
                    var target = Path.Combine(directory, SafeFolderName(manifest.Id));
                    var existing = FoldersOf(directory, manifest.Id).ToList();
                    if (Directory.Exists(target) && !existing.Contains(target)) existing.Add(target);
                    foreach (var old in existing)
                    {
                        var aside = Path.Combine(directory, OldPrefix + Guid.NewGuid().ToString("N"));
                        Directory.Move(old, aside);
                        moved.Add((old, aside));
                    }
                    Directory.Move(folder, target);
                    foreach (var (_, aside) in moved) TryDelete(aside);
                    done.Add($"{(existing.Count > 0 ? "actualizado" : "instalado")} {manifest.Id} {manifest.Version}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    foreach (var (from, aside) in moved)
                        try { Directory.Move(aside, from); } catch (Exception undo) when (undo is IOException or UnauthorizedAccessException) { done.Add($"no se pudo recuperar {from}: {undo.Message}"); }
                    done.Add($"no se pudo instalar {manifest.Id}: {ex.Message}");
                }
            }
        }
        return done;
    }

    /// <summary>Marca un plugin externo para borrarlo al arrancar. false si no hay ninguna carpeta con ese id.</summary>
    public static bool MarkForRemoval(string directory, string id)
    {
        if (!FoldersOf(directory, id).Any()) return false;
        CancelPending(directory, id); // una actualización preparada lo volvería a instalar
        var remove = Path.Combine(directory, RemoveFolder);
        Directory.CreateDirectory(remove);
        File.WriteAllText(Path.Combine(remove, MarkerName(id)), id);
        return true;
    }

    /// <summary>Deshace lo pendiente de un plugin (instalación o desinstalación). true si había algo.</summary>
    public static bool CancelPending(string directory, string id)
    {
        var any = false;
        var remove = Path.Combine(directory, RemoveFolder);
        if (Directory.Exists(remove))
            foreach (var marker in Directory.GetFiles(remove).Where(m => MarkerId(m).Equals(id, StringComparison.OrdinalIgnoreCase))) { File.Delete(marker); any = true; }
        foreach (var staged in FoldersOf(Path.Combine(directory, StagingFolder), id).ToList()) { Directory.Delete(staged, recursive: true); any = true; }
        return any;
    }

    // ---- Instalar desde un .zip ----

    public sealed record StageResult(PluginManifest? Manifest, string? Error);

    /// <summary>
    /// Valida un paquete (.zip con plugin.json y sus .dll, en la raíz o dentro de una única carpeta) y lo deja listo para
    /// el siguiente arranque. No ejecuta nada del plugin: solo se lee su manifiesto. Con <paramref name="expectedId"/>, el
    /// paquete tiene que ser ese plugin (el que se eligió en el catálogo).
    /// </summary>
    public static StageResult Stage(Stream zip, string directory, string? expectedId = null)
    {
        ZipArchive archive;
        try { archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true); }
        catch (InvalidDataException) { return new StageResult(null, "no es un .zip válido"); }

        using (archive)
        {
            if (archive.Entries.Count > MaxFiles) return new StageResult(null, "el paquete tiene demasiados archivos");
            var files = archive.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
            var manifestEntry = files.Where(e => e.Name.Equals("plugin.json", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName.Count(c => c == '/'))
                .FirstOrDefault();
            if (manifestEntry == null) return new StageResult(null, "el paquete no tiene plugin.json");
            if (manifestEntry.Length > MaxManifestBytes) return new StageResult(null, "plugin.json es demasiado grande");
            // La carpeta del plugin dentro del zip: la raíz o la que contiene plugin.json
            var root = manifestEntry.FullName[..^manifestEntry.Name.Length];

            PluginManifest manifest;
            try
            {
                using var reader = new StreamReader(manifestEntry.Open());
                manifest = PluginManifest.Parse(reader.ReadToEnd());
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                return new StageResult(null, $"plugin.json no válido: {ex.Message}");
            }
            var errors = manifest.Validate();
            if (errors.Count > 0) return new StageResult(manifest, string.Join("; ", errors));
            if (expectedId != null && !manifest.Id.Equals(expectedId, StringComparison.OrdinalIgnoreCase))
                return new StageResult(manifest, $"el paquete es de \"{manifest.Id}\", no de \"{expectedId}\"");
            if (!files.Any(e => e.FullName.Equals(root + manifest.Assembly, StringComparison.OrdinalIgnoreCase)))
                return new StageResult(manifest, $"el paquete no tiene {manifest.Assembly} junto a plugin.json");
            if (files.Sum(e => e.Length) > MaxUnpackedBytes)
                return new StageResult(manifest, "el paquete descomprimido ocupa demasiado");

            var target = Path.Combine(directory, StagingFolder, SafeFolderName(manifest.Id));
            var temp = Path.Combine(directory, StagingFolder, TempPrefix + Guid.NewGuid().ToString("N"));
            var fullTemp = Path.GetFullPath(temp) + Path.DirectorySeparatorChar;
            try
            {
                Directory.CreateDirectory(temp);
                long written = 0;
                foreach (var entry in files.Where(e => e.FullName.StartsWith(root, StringComparison.Ordinal)))
                {
                    var relative = entry.FullName[root.Length..];
                    // En Linux se distinguen mayúsculas: estos dos se buscan luego por su nombre exacto
                    if (entry == manifestEntry) relative = "plugin.json";
                    else if (relative.Equals(manifest.Assembly, StringComparison.OrdinalIgnoreCase)) relative = manifest.Assembly;
                    var path = Path.GetFullPath(Path.Combine(temp, relative));
                    // Nada fuera de su carpeta ("../", rutas absolutas)
                    if (!path.StartsWith(fullTemp, StringComparison.Ordinal)) return new StageResult(manifest, $"ruta no permitida en el paquete: {entry.FullName}");
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    // El tamaño declarado en el zip puede mentir: se cuenta lo que sale de verdad
                    using var source = entry.Open();
                    using var output = File.Create(path);
                    var buffer = new byte[81920];
                    int read;
                    while ((read = source.Read(buffer)) > 0)
                    {
                        if ((written += read) > MaxUnpackedBytes) return new StageResult(manifest, "el paquete descomprimido ocupa demasiado");
                        output.Write(buffer, 0, read);
                    }
                }
                CancelPending(directory, manifest.Id);
                Directory.Move(temp, target);
                return new StageResult(manifest, null);
            }
            catch (InvalidDataException)
            {
                return new StageResult(manifest, "el .zip está dañado");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new StageResult(manifest, $"no se pudo guardar el plugin en el servidor: {ex.Message}");
            }
            finally
            {
                TryDelete(temp);
            }
        }
    }

    // ---- Utilidades ----

    /// <summary>Carpetas de plugin (no las de .staging/.remove) cuyo plugin.json dice ese id.</summary>
    internal static IEnumerable<string> FoldersOf(string directory, string id)
    {
        if (!Directory.Exists(directory)) yield break;
        foreach (var folder in Directory.GetDirectories(directory))
        {
            if (Path.GetFileName(folder).StartsWith('.')) continue;
            // Si su plugin.json no se puede leer, el id con el que aparece en Ajustes es el nombre de la carpeta
            var known = TryManifest(folder)?.Id ?? (File.Exists(Path.Combine(folder, "plugin.json")) ? Path.GetFileName(folder) : null);
            if (known?.Equals(id, StringComparison.OrdinalIgnoreCase) == true) yield return folder;
        }
    }

    private static PluginManifest? TryManifest(string folder)
    {
        var path = Path.Combine(folder, "plugin.json");
        if (!File.Exists(path)) return null;
        try { return PluginManifest.Parse(File.ReadAllText(path)); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException) { return null; }
    }

    // El id ya se validó (letras, números, '.', '-', '_'), pero el nombre de carpeta no debe depender de eso
    private static string SafeFolderName(string id) => string.Concat(id.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')).Trim('.');

    // El nombre de la marca puede perder caracteres; el id completo va dentro (las antiguas estaban vacías)
    private static string MarkerName(string id) => SafeFolderName(id) is { Length: > 0 } name ? name : Guid.NewGuid().ToString("N");
    private static string MarkerId(string marker)
    {
        try { return File.ReadAllText(marker).Trim() is { Length: > 0 } id ? id : Path.GetFileName(marker); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Path.GetFileName(marker); }
    }

    private static void TryDelete(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
