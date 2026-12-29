using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QuimeraReader.Plugins;

namespace QuimeraReader.API.Plugins;

/// <summary>
/// Un plugin que el servidor intentó cargar, para Ajustes → Plugins y el log de arranque. <paramref name="Official"/>:
/// publicado por el proyecto QuimeraReader (hoy, los incluidos; con la firma, también los descargados del catálogo oficial).
/// <paramref name="Disabled"/>: el administrador lo apagó (no se cargó a propósito). <paramref name="Replaces"/>: versión
/// del plugin incluido con el mismo id a la que sustituye este externo (una actualización instalada a mano).
/// </summary>
public sealed record PluginInfo(string Id, string Name, string Version, string Author, string Source, bool Loaded, string? Error,
    bool Official = false, bool Disabled = false, string? Replaces = null, string? Description = null);

/// <summary>Plugins de este arranque. Instalar, activar o quitar uno exige reiniciar (adr/0002).</summary>
public sealed class PluginCatalog
{
    private readonly List<PluginInfo> _plugins = new();
    private readonly Dictionary<Assembly, string> _assemblies = new();

    /// <summary>Los oficiales primero; dentro de cada grupo, en el orden en que se cargaron.</summary>
    public IReadOnlyList<PluginInfo> Plugins { get { lock (_plugins) return _plugins.OrderByDescending(p => p.Official).ToList(); } }

    /// <summary>Plugins desactivados al arrancar (para saber si un cambio está pendiente de reinicio).</summary>
    public IReadOnlySet<string> DisabledAtStartup { get; internal set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Carpeta de los plugins externos de este servidor.</summary>
    public string Directory { get; internal set; } = PluginOptions.DefaultDirectory;

    /// <summary>Lo que se aplicó al arrancar (instalaciones, actualizaciones y desinstalaciones pendientes).</summary>
    public IReadOnlyList<string> AppliedAtStartup { get; internal set; } = [];

    /// <summary>El id del plugin al que pertenece un tipo (un formato, un proveedor…), o null si es del núcleo.</summary>
    public string? PluginOf(Type type) =>
        _assemblies.GetValueOrDefault(type.Assembly)
        // Un tipo de otra .dll del mismo plugin: comparte su contexto de carga
        ?? (AssemblyLoadContext.GetLoadContext(type.Assembly) is { } context && context != AssemblyLoadContext.Default
            ? _assemblies.FirstOrDefault(a => AssemblyLoadContext.GetLoadContext(a.Key) == context).Value : null);

    /// <summary>Apunta un fallo de un plugin ya cargado (p. ej. un formato que no se pudo crear) para enseñarlo en Ajustes.</summary>
    internal void ReportError(string id, string error)
    {
        lock (_plugins)
        {
            var i = _plugins.FindIndex(p => p.Loaded && p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (i >= 0 && _plugins[i].Error?.Contains(error) != true)
                _plugins[i] = _plugins[i] with { Error = _plugins[i].Error is { } old ? $"{old}; {error}" : error };
        }
    }

    internal void Add(PluginInfo info, Assembly? assembly = null)
    {
        _plugins.Add(info);
        if (assembly != null && info.Loaded) _assemblies[assembly] = info.Id;
    }
}

/// <summary>
/// Carga los plugins antes de construir el servidor (fase 4 de adr/0002):
/// <list type="bullet">
/// <item><b>Incluidos</b>: vienen compilados con el servidor (hoy, cómics). Usan exactamente el mismo contrato que un plugin
/// externo; no son código de terceros, así que no dependen de QUIMERA_PLUGINS. Se pueden desactivar, no desinstalar.</item>
/// <item><b>Externos</b>: cada subcarpeta de <c>/config/plugins</c> (o QUIMERA_PLUGINS_DIR) con su plugin.json y sus
/// .dll, en su propio AssemblyLoadContext. Hace falta QUIMERA_PLUGINS. Como la firma (fase 5) aún no existe, todo
/// plugin externo cuenta como «sin firmar»: solo se carga con QUIMERA_PLUGINS_DEV y el ajuste «Permitir plugins sin
/// firmar» activado.</item>
/// <item><b>Actualizar el oficial sin una versión nueva del servidor</b>: un externo con el mismo id que un incluido y
/// una versión mayor lo sustituye (con las mismas condiciones que cualquier externo). Si falla, se carga el incluido.</item>
/// </list>
/// Lo que se cambia desde Ajustes (activar, desactivar, instalar, desinstalar) se aplica en el siguiente arranque: un
/// plugin cargado no se puede descargar en caliente.
/// </summary>
public static class PluginLoader
{
    public const string DirectoryVariable = "QUIMERA_PLUGINS_DIR";

    /// <summary>Plugins que vienen con el servidor.</summary>
    public static IEnumerable<IQuimeraPlugin> BundledPlugins() => [new QuimeraReader.Plugins.Comics.ComicsPlugin()];

    public static PluginCatalog Register(IServiceCollection services, PluginOptions options, IConfiguration configuration, string dbPath)
    {
        var directory = configuration[DirectoryVariable] ?? PluginOptions.DefaultDirectory;
        var disabled = PluginStore.ReadDisabled(dbPath);
        var catalog = new PluginCatalog
        {
            Directory = directory,
            DisabledAtStartup = disabled,
            AppliedAtStartup = Safely(() => PluginStore.ApplyPending(directory), ex => [$"no se pudieron aplicar los cambios pendientes: {ex.Message}"]),
        };
        var allowUnsigned = options.DevMode && ReadBool(dbPath, PluginOptions.AllowUnsignedSettingKey);
        // Una carpeta de plugins ilegible no impide arrancar
        var external = options.Enabled ? Safely(() => ReadExternal(directory), ex => [new ExternalEntry(directory, null, ex.Message)]) : [];
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var plugin in BundledPlugins())
        {
            var manifest = EmbeddedManifest(plugin.GetType().Assembly);
            var bundled = new PluginInfo(plugin.Id, manifest?.Name ?? plugin.Id, manifest?.Version ?? "", manifest?.Author ?? "QuimeraReader",
                "bundled", true, null, Official: true, Description: manifest?.Description);
            ids.Add(plugin.Id);

            if (disabled.Contains(plugin.Id))
            {
                catalog.Add(bundled with { Loaded = false, Disabled = true });
                // Su actualización instalada tampoco se carga: el id entero está apagado
                foreach (var e in external.Where(e => e.Manifest?.Id.Equals(plugin.Id, StringComparison.OrdinalIgnoreCase) == true).ToList())
                {
                    external.Remove(e);
                    catalog.Add(Info(e.Manifest!, false, null) with { Disabled = true, Replaces = bundled.Version });
                }
                continue;
            }

            // Una versión más nueva del mismo plugin, instalada a mano: sustituye a la incluida si se puede cargar
            var update = external.FirstOrDefault(e => e.Manifest?.Id.Equals(plugin.Id, StringComparison.OrdinalIgnoreCase) == true);
            if (update != null)
            {
                external.Remove(update);
                if (IsNewer(update.Manifest!.Version, bundled.Version))
                {
                    var (info, assembly) = TryLoad(services, update, allowUnsigned, catalog.ReportError);
                    if (info.Loaded)
                    {
                        catalog.Add(info with { Replaces = bundled.Version }, assembly);
                        continue;
                    }
                    catalog.Add(info with { Replaces = bundled.Version });
                }
                else
                {
                    catalog.Add(Info(update.Manifest!, false, $"la versión {update.Manifest!.Version} no es más nueva que la incluida ({bundled.Version})"));
                }
            }

            try
            {
                PluginServices.Configure(services, plugin, catalog.ReportError);
            }
            catch (Exception ex)
            {
                catalog.Add(bundled with { Loaded = false, Error = ex.Message });
                continue;
            }
            catalog.Add(bundled, plugin.GetType().Assembly);
        }

        foreach (var entry in external)
        {
            if (entry.Manifest == null) { catalog.Add(new PluginInfo(entry.FolderName, entry.FolderName, "", "", "external", false, entry.Error)); continue; }
            if (disabled.Contains(entry.Manifest.Id)) { catalog.Add(Info(entry.Manifest, false, null) with { Disabled = true }); continue; }
            if (ids.Contains(entry.Manifest.Id)) { catalog.Add(Info(entry.Manifest, false, "ya hay un plugin cargado con ese id")); continue; }

            var (info, assembly) = TryLoad(services, entry, allowUnsigned, catalog.ReportError);
            if (info.Loaded) ids.Add(entry.Manifest.Id);
            catalog.Add(info, assembly);
        }

        services.AddSingleton(catalog);
        return catalog;
    }

    /// <summary>Carga los plugins de <paramref name="directory"/> (una subcarpeta por plugin). Lo usan las pruebas.</summary>
    public static IEnumerable<PluginInfo> LoadExternal(IServiceCollection services, string directory, bool allowUnsigned, ISet<string> loadedIds)
    {
        foreach (var entry in ReadExternal(directory))
        {
            if (entry.Manifest == null) { yield return new PluginInfo(entry.FolderName, entry.FolderName, "", "", "external", false, entry.Error); continue; }
            if (loadedIds.Contains(entry.Manifest.Id)) { yield return Info(entry.Manifest, false, "ya hay un plugin cargado con ese id"); continue; }
            var (info, _) = TryLoad(services, entry, allowUnsigned);
            if (info.Loaded) loadedIds.Add(entry.Manifest.Id);
            yield return info;
        }
    }

    private static T Safely<T>(Func<T> action, Func<Exception, T> fallback)
    {
        try { return action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return fallback(ex); }
    }

    /// <summary>Una carpeta de plugin externo: su manifiesto, o el motivo por el que no se pudo leer.</summary>
    public sealed record ExternalEntry(string Folder, PluginManifest? Manifest, string? Error)
    {
        public string FolderName => Path.GetFileName(Folder);
    }

    public static List<ExternalEntry> ReadExternal(string directory)
    {
        var entries = new List<ExternalEntry>();
        if (!System.IO.Directory.Exists(directory)) return entries;
        foreach (var folder in System.IO.Directory.GetDirectories(directory).Order(StringComparer.Ordinal))
        {
            // .staging y .remove son de PluginStore: lo pendiente de instalar o quitar no se carga
            if (Path.GetFileName(folder).StartsWith('.')) continue;
            var manifestPath = Path.Combine(folder, "plugin.json");
            if (!File.Exists(manifestPath)) continue;
            try
            {
                var manifest = PluginManifest.Parse(File.ReadAllText(manifestPath));
                var errors = manifest.Validate();
                entries.Add(errors.Count > 0 ? new ExternalEntry(folder, manifest, string.Join("; ", errors)) : new ExternalEntry(folder, manifest, null));
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                entries.Add(new ExternalEntry(folder, null, $"plugin.json no válido: {ex.Message}"));
            }
        }
        return entries;
    }

    private static (PluginInfo Info, Assembly? Assembly) TryLoad(IServiceCollection services, ExternalEntry entry, bool allowUnsigned,
        Action<string, string>? onError = null)
    {
        var manifest = entry.Manifest!;
        if (entry.Error != null) return (Info(manifest, false, entry.Error), null);
        if (!allowUnsigned) return (Info(manifest, false, "sin firmar: actívalo con QUIMERA_PLUGINS_DEV y «Permitir plugins sin firmar»"), null);

        try
        {
            var plugin = Instantiate(Path.Combine(entry.Folder, manifest.Assembly), manifest.Id);
            PluginServices.Configure(services, plugin, onError);
            return (Info(manifest, true, null), plugin.GetType().Assembly);
        }
        catch (Exception ex)
        {
            var error = ex is TargetInvocationException { InnerException: { } inner } ? inner.Message : ex.Message;
            return (Info(manifest, false, error), null);
        }
    }

    private static PluginInfo Info(PluginManifest manifest, bool loaded, string? error) =>
        new(manifest.Id, manifest.Name, manifest.Version, manifest.Author, "external", loaded, error, Description: manifest.Description);

    /// <summary>Si la versión <paramref name="candidate"/> es mayor que <paramref name="current"/> ("1.2.0" &gt; "1.1.9").</summary>
    public static bool IsNewer(string? candidate, string? current) =>
        ParseVersion(candidate) is { } a && (ParseVersion(current) is not { } b || a > b);

    private static Version? ParseVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var core = value.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        return Version.TryParse(core.Contains('.') ? core : core + ".0", out var v) ? v : null;
    }

    /// <summary>plugin.json incrustado en el ensamblado de un plugin incluido (recurso "plugin.json").</summary>
    public static PluginManifest? EmbeddedManifest(Assembly assembly)
    {
        using var stream = assembly.GetManifestResourceStream("plugin.json");
        if (stream == null) return null;
        using var reader = new StreamReader(stream);
        return PluginManifest.Parse(reader.ReadToEnd());
    }

    private static IQuimeraPlugin Instantiate(string assemblyPath, string expectedId)
    {
        if (!File.Exists(assemblyPath)) throw new FileNotFoundException($"no existe {Path.GetFileName(assemblyPath)}");
        assemblyPath = Path.GetFullPath(assemblyPath);
        var context = new PluginLoadContext(assemblyPath);
        var assembly = context.LoadFromAssemblyPath(assemblyPath);
        var types = assembly.GetExportedTypes()
            .Where(t => typeof(IQuimeraPlugin).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false })
            .ToList();
        if (types.Count != 1)
            throw new InvalidOperationException($"{Path.GetFileName(assemblyPath)} debe tener una clase pública que implemente IQuimeraPlugin (tiene {types.Count})");

        var plugin = (IQuimeraPlugin)Activator.CreateInstance(types[0])!;
        if (!string.Equals(plugin.Id, expectedId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"el plugin dice llamarse \"{plugin.Id}\" pero plugin.json dice \"{expectedId}\"");
        return plugin;
    }

    // Los ajustes viven en la base de datos, pero los servicios se registran antes de que exista el contenedor: se leen
    // directamente. Una base nueva o sin la tabla equivale a «no».
    internal static string? ReadSetting(string dbPath, string key)
    {
        if (!File.Exists(dbPath)) return null;
        try
        {
            using var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Value FROM SystemSettings WHERE Key = $key LIMIT 1";
            command.Parameters.AddWithValue("$key", key);
            return command.ExecuteScalar() as string;
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private static bool ReadBool(string dbPath, string key) => bool.TryParse(ReadSetting(dbPath, key), out var value) && value;

    /// <summary>
    /// Cada plugin resuelve sus propias dependencias desde su carpeta (su .deps.json), salvo los contratos y el
    /// framework, que se comparten con el servidor: así un IBookFormatHandler del plugin es el mismo tipo que el del
    /// servidor y dos plugins pueden usar versiones distintas de una misma librería.
    /// </summary>
    private sealed class PluginLoadContext(string mainAssemblyPath) : AssemblyLoadContext(Path.GetFileNameWithoutExtension(mainAssemblyPath), isCollectible: false)
    {
        private readonly AssemblyDependencyResolver _resolver = new(mainAssemblyPath);

        protected override Assembly? Load(AssemblyName name)
        {
            if (IsShared(name.Name) && InServer(name)) return null; // contexto por defecto: el del servidor
            var path = _resolver.ResolveAssemblyToPath(name);
            return path != null ? LoadFromAssemblyPath(path) : null;
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return path != null ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;
        }

        // Un Microsoft.Extensions.* que el servidor no trae lo pone el plugin
        private static bool InServer(AssemblyName name)
        {
            if (name.Name == typeof(IQuimeraPlugin).Assembly.GetName().Name) return true;
            try { return Default.LoadFromAssemblyName(name) != null; }
            catch (Exception ex) when (ex is IOException or BadImageFormatException) { return false; }
        }

        private static bool IsShared(string? name) =>
            name != null && (name == typeof(IQuimeraPlugin).Assembly.GetName().Name
                             || name.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal));
    }
}
