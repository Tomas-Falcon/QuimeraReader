using System.IO.Compression;
using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using QuimeraReader.API.Plugins;
using QuimeraReader.Infrastructure.Services;
using QuimeraReader.Plugins;
using QuimeraReader.Plugins.Comics;
using QuimeraReader.Plugins.Comics.Metadata;

namespace QuimeraReader.Tests.Plugins;

/// <summary>Activar, desactivar, instalar y quitar plugins desde Ajustes, y lo que les pasa a los libros de un plugin apagado.</summary>
public sealed class PluginManagementTests : IDisposable
{
    private readonly string _dir = ComicTestFiles.TempDir("qr-plugin-store-");

    public void Dispose()
    {
        QuimeraReader.Tests.Common.SqlitePools.Release(Path.Combine(_dir, "test.db"));
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string Manifest(string id = "demo.plugin", string version = "1.0.0", string assembly = "Demo.dll") =>
        $$"""{ "id": "{{id}}", "name": "Demo", "author": "Yo", "version": "{{version}}", "contract": "1.0", "assembly": "{{assembly}}" }""";

    private static MemoryStream Zip(params (string Path, string Content)[] entries)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open());
                writer.Write(content);
            }
        }
        stream.Position = 0;
        return stream;
    }

    private string Db(params (string Key, string Value)[] settings)
    {
        var path = Path.Combine(_dir, "test.db");
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        using var create = connection.CreateCommand();
        create.CommandText = "CREATE TABLE IF NOT EXISTS SystemSettings (Key TEXT PRIMARY KEY, Value TEXT)";
        create.ExecuteNonQuery();
        foreach (var (key, value) in settings)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO SystemSettings (Key, Value) VALUES ($k, $v)";
            insert.Parameters.AddWithValue("$k", key);
            insert.Parameters.AddWithValue("$v", value);
            insert.ExecuteNonQuery();
        }
        return path;
    }

    private static Microsoft.Extensions.Configuration.IConfiguration Config(string pluginsDir) =>
        new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [PluginLoader.DirectoryVariable] = pluginsDir })
            .Build();

    // ---- Desactivar ----

    [Fact]
    public void DisabledBundledPlugin_IsNotLoaded_AndItsFormatsDisappear()
    {
        var db = Db((PluginStore.DisabledSettingKey, PluginStore.SerializeDisabled([ComicsPlugin.PluginId])));
        var services = new ServiceCollection();

        var catalog = PluginLoader.Register(services, new PluginOptions(Enabled: false, DevMode: false), Config(Path.Combine(_dir, "plugins")), db);

        catalog.Plugins.Should().ContainSingle(p => p.Id == ComicsPlugin.PluginId && !p.Loaded && p.Disabled && p.Error == null);
        catalog.DisabledAtStartup.Should().Contain(ComicsPlugin.PluginId);
        using var provider = services.BuildServiceProvider();
        new BookFormatRegistry(provider.GetServices<IBookFormatHandler>()).Find("x.cbz").Should().BeNull();
    }

    [Fact]
    public void DisabledList_RoundTrips_AndIgnoresGarbage()
    {
        PluginStore.ParseDisabled(PluginStore.SerializeDisabled(["b", "A", "a"])).Should().BeEquivalentTo(["A", "b"]);
        PluginStore.ParseDisabled("no es json").Should().BeEmpty();
        PluginStore.ParseDisabled(null).Should().BeEmpty();
    }

    // ---- Libros de un plugin apagado ----

    [Fact]
    public void BookOfAMissingPlugin_IsUnavailable_AndSaysWhichPluginItNeeds()
    {
        var registry = new BookFormatRegistry([]);
        registry.SetKnownOwners(new Dictionary<string, PluginFormatOwner> { [".cbz"] = new(ComicsPlugin.PluginId, "Cómics y manga", "comic") });

        registry.ReaderOf("/library/Invencible 1.cbz").Should().Be(BookFormatRegistry.UnavailableReader);
        registry.FormatOf("/library/Invencible 1.cbz").Should().Be("comic");
        registry.RequiredPluginOf("/library/Invencible 1.cbz").Should().Be("Cómics y manga");
        registry.KnownExtensions.Should().Contain(".cbz", "la auditoría no debe dar sus archivos por perdidos");
        registry.IsBookFile("nuevo.cbz").Should().BeFalse("no se importa sin su plugin");

        // Los EPUB y los libros sin archivo no dependen de ningún plugin
        registry.ReaderOf("/library/libro.epub").Should().Be("epub");
        registry.ReaderOf(null).Should().Be("epub");
        registry.RequiredPluginOf("/library/libro.epub").Should().BeNull();
        // Una extensión que ningún plugin atendió nunca
        registry.ReaderOf("/library/raro.xyz").Should().Be(BookFormatRegistry.UnavailableReader);
        registry.RequiredPluginOf("/library/raro.xyz").Should().BeNull();
    }

    [Fact]
    public void ActivePlugin_StillOpensItsBooks()
    {
        var registry = new BookFormatRegistry([new ComicBookFormatHandler()]);
        registry.SetKnownOwners(new Dictionary<string, PluginFormatOwner> { [".cbz"] = new(ComicsPlugin.PluginId, "Cómics y manga", "comic") });

        registry.ReaderOf("a.cbz").Should().Be("pages");
        registry.RequiredPluginOf("a.cbz").Should().BeNull();
        registry.Conflicts.Should().BeEmpty();
    }

    // ---- Sin conexión: lo decide el plugin ----

    [Fact]
    public void Offline_IsWhatThePluginDeclares()
    {
        new ComicBookFormatHandler().Offline.Should().Be(OfflineMode.Pages);
        var registry = new BookFormatRegistry([new ComicBookFormatHandler(), new SilentPagesFormat()]);

        registry.OfflineOf("a.cbz").Should().Be("pages");
        registry.OfflineOf("a.silent").Should().Be("none", "un plugin que no lo declara no se descarga");
        registry.OfflineOf("libro.epub").Should().Be("file");
        registry.OfflineOf(null).Should().Be("file");
        new BookFormatRegistry([]).OfflineOf("a.cbz").Should().Be("none", "sin su plugin no se puede guardar");
    }

    [Fact]
    public void OfflinePage_DefaultsToTheOnlinePage()
    {
        using IPageSource source = new SilentPagesFormat.Source();
        var (content, type) = source.OpenOfflinePage(0);
        type.Should().Be("image/png");
        content.Length.Should().Be(3);
    }

    // Un formato de páginas que no dice nada sobre leer sin conexión (contrato 1.2)
    private sealed class SilentPagesFormat : IBookFormatHandler
    {
        public string FormatId => "silent";
        public IReadOnlyCollection<string> Extensions { get; } = [".silent"];
        public ReaderKind ReaderKind => ReaderKind.Pages;
        public Task<BookFileMetadata> ReadMetadataAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(new BookFileMetadata());
        public IPageSource OpenPages(string path) => new Source();

        public sealed class Source : IPageSource
        {
            public int PageCount => 1;
            public ReadingDirection Direction => ReadingDirection.LeftToRight;
            public (Stream Content, string ContentType) OpenPage(int index) => (new MemoryStream([1, 2, 3]), "image/png");
            public void Dispose() { }
        }
    }

    [Fact]
    public void TwoFormatsForOneExtension_AreReportedAsConflict()
    {
        var registry = new BookFormatRegistry([new ComicBookFormatHandler(), new ComicBookFormatHandler()]);

        registry.Conflicts.Should().ContainKey(".cbz");
        registry.Conflicts[".cbz"].Should().HaveCount(2);
    }

    // ---- Instalar desde un .zip ----

    [Fact]
    public void Stage_ValidPackage_InAFolder_IsUnpackedForNextStart()
    {
        var plugins = Path.Combine(_dir, "plugins");
        using var zip = Zip(("demo/plugin.json", Manifest()), ("demo/Demo.dll", "x"), ("demo/lib/Otra.dll", "y"));

        var result = PluginStore.Stage(zip, plugins);

        result.Error.Should().BeNull();
        result.Manifest!.Id.Should().Be("demo.plugin");
        File.Exists(Path.Combine(plugins, PluginStore.StagingFolder, "demo.plugin", "Demo.dll")).Should().BeTrue();
        File.Exists(Path.Combine(plugins, PluginStore.StagingFolder, "demo.plugin", "lib", "Otra.dll")).Should().BeTrue();
        PluginStore.ListPending(plugins).Should().ContainSingle(p => p.Id == "demo.plugin" && p.Action == "install" && p.Version == "1.0.0");
        PluginLoader.ReadExternal(plugins).Should().BeEmpty("lo preparado no se carga hasta aplicarlo");
    }

    [Theory]
    [InlineData("no-manifest")]
    [InlineData("no-dll")]
    [InlineData("bad-contract")]
    [InlineData("zip-slip")]
    public void Stage_RejectsBadPackages(string kind)
    {
        var plugins = Path.Combine(_dir, "plugins");
        using var zip = kind switch
        {
            "no-manifest" => Zip(("Demo.dll", "x")),
            "no-dll" => Zip(("plugin.json", Manifest())),
            "bad-contract" => Zip(("plugin.json", Manifest().Replace("\"1.0\"", "\"9.0\"")), ("Demo.dll", "x")),
            _ => Zip(("plugin.json", Manifest()), ("Demo.dll", "x"), ("../../fuera.txt", "malo")),
        };

        var result = PluginStore.Stage(zip, plugins);

        result.Error.Should().NotBeNull();
        File.Exists(Path.Combine(_dir, "fuera.txt")).Should().BeFalse();
        Directory.Exists(Path.Combine(plugins, PluginStore.StagingFolder, "demo.plugin")).Should().BeFalse();
    }

    [Fact]
    public void Stage_NotAZip_IsRejected()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("hola"));
        PluginStore.Stage(stream, Path.Combine(_dir, "plugins")).Error.Should().Contain("zip");
    }

    [Fact]
    public void ApplyPending_ReplacesTheOldVersion_AndRemovesUninstalled()
    {
        var plugins = Path.Combine(_dir, "plugins");
        var old = Path.Combine(plugins, "carpeta-vieja");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "plugin.json"), Manifest(version: "1.0.0"));
        var gone = Path.Combine(plugins, "otro");
        Directory.CreateDirectory(gone);
        File.WriteAllText(Path.Combine(gone, "plugin.json"), Manifest(id: "otro.plugin"));

        using (var zip = Zip(("plugin.json", Manifest(version: "1.1.0")), ("Demo.dll", "x")))
            PluginStore.Stage(zip, plugins).Error.Should().BeNull();
        PluginStore.MarkForRemoval(plugins, "otro.plugin").Should().BeTrue();
        PluginStore.MarkForRemoval(plugins, "no.existe").Should().BeFalse();

        var applied = PluginStore.ApplyPending(plugins);

        applied.Should().Contain(a => a.StartsWith("actualizado demo.plugin 1.1.0")).And.Contain("desinstalado otro.plugin");
        Directory.Exists(old).Should().BeFalse();
        Directory.Exists(gone).Should().BeFalse();
        PluginLoader.ReadExternal(plugins).Should().ContainSingle(e => e.Manifest!.Id == "demo.plugin" && e.Manifest.Version == "1.1.0");
        PluginStore.ListPending(plugins).Should().BeEmpty();
    }

    [Fact]
    public void CancelPending_UndoesInstallAndRemoval()
    {
        var plugins = Path.Combine(_dir, "plugins");
        using (var zip = Zip(("plugin.json", Manifest()), ("Demo.dll", "x")))
            PluginStore.Stage(zip, plugins);

        PluginStore.CancelPending(plugins, "demo.plugin").Should().BeTrue();
        PluginStore.ListPending(plugins).Should().BeEmpty();
        PluginStore.CancelPending(plugins, "demo.plugin").Should().BeFalse();
    }

    // ---- Actualizar el oficial con un externo ----

    [Fact]
    public void ExternalWithBundledId_ButNotNewer_DoesNotReplaceIt()
    {
        var plugins = Path.Combine(_dir, "plugins");
        var folder = Path.Combine(plugins, "comics-viejo");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "plugin.json"), Manifest(id: ComicsPlugin.PluginId, version: "0.0.1"));

        var catalog = PluginLoader.Register(new ServiceCollection(), new PluginOptions(Enabled: true, DevMode: true), Config(plugins), Db());

        catalog.Plugins.Should().Contain(p => p.Id == ComicsPlugin.PluginId && p.Source == "bundled" && p.Loaded);
        catalog.Plugins.Should().Contain(p => p.Id == ComicsPlugin.PluginId && p.Source == "external" && !p.Loaded && p.Error!.Contains("no es más nueva"));
    }

    [Fact]
    public void NewerExternalThatCannotLoad_FallsBackToTheBundled()
    {
        var plugins = Path.Combine(_dir, "plugins");
        var folder = Path.Combine(plugins, "comics-nuevo");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "plugin.json"), Manifest(id: ComicsPlugin.PluginId, version: "99.0.0"));

        // Sin «Permitir plugins sin firmar» el externo no se carga: queda el incluido
        var catalog = PluginLoader.Register(new ServiceCollection(), new PluginOptions(Enabled: true, DevMode: true), Config(plugins), Db());

        catalog.Plugins.Should().Contain(p => p.Id == ComicsPlugin.PluginId && p.Source == "bundled" && p.Loaded);
        catalog.Plugins.Should().Contain(p => p.Source == "external" && p.Replaces != null && !p.Loaded);
    }

    [Theory]
    [InlineData("1.2.0", "1.1.9", true)]
    [InlineData("1.10.0", "1.9.0", true)]
    [InlineData("1.2.0", "1.2.0", false)]
    [InlineData("v2.0", "1.9", true)]
    [InlineData("1.3.0-beta", "1.2.0", true)]
    [InlineData("basura", "1.0.0", false)]
    [InlineData("1.0.0", "", true)]
    public void Versions_AreComparedNumerically(string candidate, string current, bool newer) =>
        PluginLoader.IsNewer(candidate, current).Should().Be(newer);

    // ---- Comic Vine ----

    private sealed class CountingHandler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(++Calls));
    }

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    [Fact]
    public async Task ComicVineLimiter_CachesIgnoringTheApiKey()
    {
        var handler = new CountingHandler(_ => Ok("{\"status_code\":1}"));
        var limiter = new ComicVineLimiter(delay: (_, _) => Task.CompletedTask);
        using var http = new HttpClient(handler);

        await limiter.GetAsync(http, "https://comicvine.gamespot.com/api/search/?api_key=AAA&query=invencible");
        var second = await limiter.GetAsync(http, "https://comicvine.gamespot.com/api/search/?api_key=BBB&query=invencible");

        second.Should().Contain("status_code");
        handler.Calls.Should().Be(1);
    }

    [Fact]
    public async Task ComicVineLimiter_StopsAtTheHourlyQuota_PerResource()
    {
        var now = new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);
        var handler = new CountingHandler(_ => Ok("{}"));
        var limiter = new ComicVineLimiter(() => now, (wait, _) => { now += wait; return Task.CompletedTask; });
        using var http = new HttpClient(handler);

        for (var i = 0; i < ComicVineLimiter.MaxPerHour; i++)
            (await limiter.GetAsync(http, $"https://comicvine.gamespot.com/api/search/?query={i}")).Should().NotBeNull();
        (await limiter.GetAsync(http, "https://comicvine.gamespot.com/api/search/?query=otra")).Should().BeNull();
        // Otro recurso tiene su propio cupo
        (await limiter.GetAsync(http, "https://comicvine.gamespot.com/api/issues/?filter=x")).Should().NotBeNull();

        now += TimeSpan.FromHours(1);
        (await limiter.GetAsync(http, "https://comicvine.gamespot.com/api/search/?query=otra")).Should().NotBeNull();
    }

    [Fact]
    public async Task ComicVineLimiter_WaitsBetweenCalls_AndBacksOffWhenThrottled()
    {
        var now = new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);
        var waits = new List<TimeSpan>();
        var handler = new CountingHandler(n => n == 2 ? new HttpResponseMessage((HttpStatusCode)429) : Ok("{}"));
        var limiter = new ComicVineLimiter(() => now, (wait, _) => { waits.Add(wait); now += wait; return Task.CompletedTask; });
        using var http = new HttpClient(handler);

        await limiter.GetAsync(http, "https://comicvine.gamespot.com/api/search/?query=a");
        (await limiter.GetAsync(http, "https://comicvine.gamespot.com/api/search/?query=b")).Should().BeNull();

        waits.Should().ContainSingle().Which.Should().Be(ComicVineLimiter.MinInterval);
        (await limiter.GetAsync(http, "https://comicvine.gamespot.com/api/search/?query=c")).Should().BeNull("bloqueado tras el 429");
        handler.Calls.Should().Be(2);

        now += ComicVineLimiter.BlockFor;
        (await limiter.GetAsync(http, "https://comicvine.gamespot.com/api/search/?query=c")).Should().NotBeNull();
    }

    [Theory]
    [InlineData("https://comicvine.gamespot.com/api/search/?query=x", "search")]
    [InlineData("https://comicvine.gamespot.com/api/issues/?filter=x", "issues")]
    [InlineData("https://comicvine.gamespot.com/api/volume/4050-1/", "volume")]
    [InlineData("https://example.com/otra", "other")]
    public void ComicVineLimiter_Resource(string url, string resource) => ComicVineLimiter.Resource(url).Should().Be(resource);
}
