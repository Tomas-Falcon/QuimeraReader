using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Data.Sqlite;
using QuimeraReader.Plugins;

namespace QuimeraReader.API.Plugins;

/// <summary>
/// Un plugin que el servidor intentó cargar, para Ajustes → Plugins y el log de arranque. <paramref name="Official"/>:
/// publicado por el proyecto QuimeraReader (hoy, los incluidos; con la firma, también los descargados del catálogo oficial).
/// </summary>
public sealed record PluginInfo(string Id, string Name, string Version, string Author, string Source, bool Loaded, string? Error, bool Official = false);

/// <summary>Plugins de este arranque. Instalar, activar o quitar uno exige reiniciar (adr/0002).</summary>
public sealed class PluginCatalog
{
    private readonly List<PluginInfo> _plugins = new();
    /// <summary>Los oficiales primero; dentro de cada grupo, en el orden en que se cargaron.</summary>
    public IReadOnlyList<PluginInfo> Plugins => _plugins.OrderByDescending(p => p.Official).ToList();
    internal void Add(PluginInfo info) => _plugins.Add(info);
}

/// <summary>
/// Carga los plugins antes de construir el servidor (fase 4 de adr/0002):
/// <list type="bullet">
/// <item><b>Incluidos</b>: vienen compilados con el servidor (hoy, cómics) y siempre están activos. Usan exactamente el
/// mismo contrato que un plugin externo; no son código de terceros, así que no dependen de QUIMERA_PLUGINS.</item>
/// <item><b>Externos</b>: cada subcarpeta de <c>/config/plugins</c> (o QUIMERA_PLUGINS_DIR) con su plugin.json y sus
/// .dll, en su propio AssemblyLoadContext. Hace falta QUIMERA_PLUGINS. Como la firma (fase 5) aún no existe, todo
/// plugin externo cuenta como «sin firmar»: solo se carga con QUIMERA_PLUGINS_DEV y el ajuste «Permitir plugins sin
/// firmar» activado.</item>
/// </list>
/// </summary>
public static class PluginLoader
{
    public const string DirectoryVariable = "QUIMERA_PLUGINS_DIR";

    /// <summary>Plugins que vienen con el servidor.</summary>
    public static IEnumerable<IQuimeraPlugin> BundledPlugins() => [new QuimeraReader.Plugins.Comics.ComicsPlugin()];

    public static PluginCatalog Register(IServiceCollection services, PluginOptions options, IConfiguration configuration, string dbPath)
    {
        var catalog = new PluginCatalog();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var plugin in BundledPlugins())
        {
            plugin.ConfigureServices(services);
            ids.Add(plugin.Id);
            var manifest = EmbeddedManifest(plugin.GetType().Assembly);
            catalog.Add(new PluginInfo(plugin.Id, manifest?.Name ?? plugin.Id, manifest?.Version ?? "", manifest?.Author ?? "QuimeraReader", "bundled", true, null, Official: true));
        }

        if (options.Enabled)
        {
            var directory = configuration[DirectoryVariable] ?? PluginOptions.DefaultDirectory;
            var allowUnsigned = options.DevMode && ReadAllowUnsigned(dbPath);
            foreach (var info in LoadExternal(services, directory, allowUnsigned, ids))
                catalog.Add(info);
        }

        services.AddSingleton(catalog);
        return catalog;
    }

    /// <summary>Carga los plugins de <paramref name="directory"/> (una subcarpeta por plugin).</summary>
    public static IEnumerable<PluginInfo> LoadExternal(IServiceCollection services, string directory, bool allowUnsigned, ISet<string> loadedIds)
    {
        if (!Directory.Exists(directory)) yield break;

        foreach (var folder in Directory.GetDirectories(directory).Order(StringComparer.Ordinal))
        {
            var manifestPath = Path.Combine(folder, "plugin.json");
            if (!File.Exists(manifestPath)) continue;

            PluginManifest? manifest = null;
            string? parseError = null;
            try
            {
                manifest = PluginManifest.Parse(File.ReadAllText(manifestPath));
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException or IOException)
            {
                parseError = ex.Message;
            }
            if (manifest == null)
            {
                yield return new PluginInfo(Path.GetFileName(folder), Path.GetFileName(folder), "", "", "external", false, $"plugin.json no válido: {parseError}");
                continue;
            }

            PluginInfo Fail(string error) => new(manifest.Id, manifest.Name, manifest.Version, manifest.Author, "external", false, error);

            var errors = manifest.Validate();
            if (errors.Count > 0) { yield return Fail(string.Join("; ", errors)); continue; }
            if (loadedIds.Contains(manifest.Id)) { yield return Fail("ya hay un plugin cargado con ese id"); continue; }
            if (!allowUnsigned) { yield return Fail("sin firmar: actívalo con QUIMERA_PLUGINS_DEV y «Permitir plugins sin firmar»"); continue; }

            IQuimeraPlugin? plugin = null;
            string? loadError = null;
            try
            {
                plugin = Instantiate(Path.Combine(folder, manifest.Assembly), manifest.Id);
                plugin.ConfigureServices(services);
            }
            catch (Exception ex)
            {
                loadError = ex is TargetInvocationException { InnerException: { } inner } ? inner.Message : ex.Message;
            }

            if (plugin == null || loadError != null) { yield return Fail(loadError ?? "no se pudo crear"); continue; }
            loadedIds.Add(manifest.Id);
            yield return new PluginInfo(manifest.Id, manifest.Name, manifest.Version, manifest.Author, "external", true, null);
        }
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
        var context = new PluginLoadContext(assemblyPath);
        var assembly = context.LoadFromAssemblyPath(Path.GetFullPath(assemblyPath));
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

    // El ajuste vive en la base de datos, pero los servicios se registran antes de que exista el contenedor: se lee
    // directamente. Una base nueva o sin la tabla equivale a «no permitido».
    private static bool ReadAllowUnsigned(string dbPath)
    {
        if (!File.Exists(dbPath)) return false;
        try
        {
            using var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Value FROM SystemSettings WHERE Key = $key LIMIT 1";
            command.Parameters.AddWithValue("$key", PluginOptions.AllowUnsignedSettingKey);
            return bool.TryParse(command.ExecuteScalar() as string, out var allow) && allow;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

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
            if (IsShared(name.Name)) return null; // contexto por defecto: el del servidor
            var path = _resolver.ResolveAssemblyToPath(name);
            return path != null ? LoadFromAssemblyPath(path) : null;
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return path != null ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;
        }

        private static bool IsShared(string? name) =>
            name != null && (name == typeof(IQuimeraPlugin).Assembly.GetName().Name
                             || name.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal));
    }
}
