using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using QuimeraReader.API.Plugins;
using QuimeraReader.Infrastructure.Providers;
using QuimeraReader.Infrastructure.Services;
using QuimeraReader.Plugins;
using QuimeraReader.Plugins.Comics;
using QuimeraReader.Tests.Integration;

namespace QuimeraReader.Tests.Plugins;

/// <summary>Un plugin que falla no afecta al servidor, e instalar, actualizar y quitar no dejan nada a medias.</summary>
public sealed class PluginIsolationTests : IDisposable
{
    private readonly string _dir = ComicTestFiles.TempDir("qr-plugin-iso-");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string Manifest(string version = "1.0.0", string id = "demo.plugin") =>
        $$"""{ "id": "{{id}}", "name": "Demo", "version": "{{version}}", "contract": "1.0", "assembly": "Demo.dll" }""";

    private static byte[] Package(params (string Path, string Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (path, content) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open());
                writer.Write(content);
            }
        return stream.ToArray();
    }

    private PluginStore.StageResult Stage(params (string, string)[] entries) => PluginStore.Stage(new MemoryStream(Package(entries)), _dir);

    // ---- Fallos del plugin ----

    private sealed class FakePlugin(Action<IServiceCollection> configure) : IQuimeraPlugin
    {
        public string Id => "demo.plugin";
        public void ConfigureServices(IServiceCollection services) => configure(services);
    }

    private sealed class ThrowingFormat : IBookFormatHandler
    {
        public ThrowingFormat() => throw new InvalidOperationException("sin licencia");
        public string FormatId => "x";
        public IReadOnlyCollection<string> Extensions => [".x"];
        public ReaderKind ReaderKind => ReaderKind.Pages;
        public Task<BookFileMetadata> ReadMetadataAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IPageSource OpenPages(string path) => throw new NotSupportedException();
    }

    private sealed class ThrowingService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("no arranca");
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public void ConfigureServicesThatThrows_LeavesNothingRegistered()
    {
        var services = new ServiceCollection();
        var act = () => PluginServices.Configure(services, new FakePlugin(s =>
        {
            s.AddSingleton<IBookFormatHandler, ComicBookFormatHandler>();
            throw new InvalidOperationException("a medias");
        }), null);

        act.Should().Throw<InvalidOperationException>();
        services.Should().BeEmpty();
    }

    [Fact]
    public async Task BrokenServices_AreLeftOut_AndReported_WhileTheRestWorks()
    {
        var errors = new List<string>();
        var services = new ServiceCollection();
        PluginServices.Configure(services, new FakePlugin(s =>
        {
            s.AddSingleton<IBookFormatHandler, ThrowingFormat>();
            s.AddSingleton<IBookFormatHandler, ComicBookFormatHandler>();
            s.AddSingleton<IHostedService, ThrowingService>();
        }), (id, error) => errors.Add($"{id}: {error}"));
        using var provider = services.BuildServiceProvider();

        var registry = new BookFormatRegistry(provider.GetServices<IBookFormatHandler>());
        foreach (var hosted in provider.GetServices<IHostedService>()) await hosted.StartAsync(default);

        registry.Extensions.Should().Contain(".cbz").And.NotContain(".x");
        registry.Conflicts.Should().BeEmpty();
        errors.Should().Contain(e => e.StartsWith("demo.plugin") && e.Contains("sin licencia")).And.Contain(e => e.Contains("no arranca"));
    }

    private sealed class StuckProvider : IBookMetadataProvider
    {
        public string Id => "stuck";
        public string Name => "Stuck";
        public IReadOnlyCollection<string> FormatIds => ["comic"];
        public Task<IReadOnlyList<MetadataResult>> SearchAsync(MetadataQuery query, CancellationToken cancellationToken = default) =>
            new TaskCompletionSource<IReadOnlyList<MetadataResult>>().Task; // no mira el token
    }

    [Fact]
    public async Task ProviderThatIgnoresCancellation_DoesNotBlockTheImport()
    {
        var before = PluginMetadataProvider.Timeout;
        PluginMetadataProvider.Timeout = TimeSpan.FromMilliseconds(100);
        try
        {
            var provider = new PluginMetadataProvider(new StuckProvider(), new PluginMetadataContext("Akira", null, null, null));
            (await provider.GetMetadataAsync("Akira").WaitAsync(TimeSpan.FromSeconds(10))).Should().BeNull();
        }
        finally { PluginMetadataProvider.Timeout = before; }
    }

    [Theory]
    [InlineData("9.0", "actualiza QuimeraReader")]
    [InlineData("0.5", "versión más nueva del plugin")]
    [InlineData("1.x", "contract")]
    public void Incompatibility_SaysWhatToDo(string contract, string expected) =>
        PluginContract.Incompatibility(contract).Should().Contain(expected);

    // ---- Instalar, actualizar y quitar ----

    [Theory]
    [InlineData("..")]
    [InlineData(".staging")]
    [InlineData("demo.")]
    public void Ids_ThatAreNotAFolderName_AreRejected(string id)
    {
        Stage(("plugin.json", Manifest(id: id)), ("Demo.dll", "x")).Error.Should().Contain("id");
        PluginStore.ListPending(_dir).Should().BeEmpty();
    }

    [Fact]
    public void NullFieldsInAManifest_AreAnError_NotACrash()
    {
        Stage(("plugin.json", """{ "id": null, "name": null }"""), ("Demo.dll", "x")).Error.Should().Contain("falta");
        Directory.CreateDirectory(Path.Combine(_dir, "roto"));
        File.WriteAllText(Path.Combine(_dir, "roto", "plugin.json"), """{ "id": null }""");
        PluginStore.MarkForRemoval(_dir, "otro").Should().BeFalse();
    }

    [Fact]
    public void CorruptPackage_IsRejected_WithoutLeftovers()
    {
        var bytes = Package(("plugin.json", Manifest()), ("Demo.dll", new string('x', 5000)));
        // Se estropean los datos comprimidos de Demo.dll (su cabecera local, 30 bytes + el nombre)
        var at = bytes.AsSpan().LastIndexOf("Demo.dll"u8);
        var first = bytes.AsSpan().IndexOf("Demo.dll"u8);
        first.Should().BeLessThan(at);
        for (var i = 0; i < 6; i++) bytes[first + 8 + i] = 0xFF;

        PluginStore.Stage(new MemoryStream(bytes), _dir).Error.Should().NotBeNull();
        Directory.GetDirectories(Path.Combine(_dir, PluginStore.StagingFolder)).Should().BeEmpty();
    }

    [Fact]
    public void HalfUnpackedPackage_IsNeverInstalled()
    {
        var half = Path.Combine(_dir, PluginStore.StagingFolder, ".tmp-1");
        Directory.CreateDirectory(half);
        File.WriteAllText(Path.Combine(half, "plugin.json"), Manifest());

        PluginStore.ListPending(_dir).Should().BeEmpty();
        PluginStore.ApplyPending(_dir).Should().BeEmpty();
        Directory.Exists(half).Should().BeFalse();
        PluginLoader.ReadExternal(_dir).Should().BeEmpty();
    }

    [Fact]
    public void UninstallingWithAnUpdateStaged_RemovesBoth()
    {
        Stage(("plugin.json", Manifest()), ("Demo.dll", "x")).Error.Should().BeNull();
        PluginStore.ApplyPending(_dir);
        Stage(("plugin.json", Manifest("2.0.0")), ("Demo.dll", "x")).Error.Should().BeNull();

        PluginStore.MarkForRemoval(_dir, "demo.plugin").Should().BeTrue();

        PluginStore.ListPending(_dir).Should().ContainSingle(p => p.Action == "remove");
        PluginStore.ApplyPending(_dir);
        PluginLoader.ReadExternal(_dir).Should().BeEmpty();
    }

    [Fact]
    public void AFolderWithAnUnreadableManifest_CanBeUninstalled()
    {
        var folder = Path.Combine(_dir, "mi plugin roto");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "plugin.json"), "{ no");

        PluginStore.MarkForRemoval(_dir, "mi plugin roto").Should().BeTrue();
        PluginStore.ListPending(_dir).Should().ContainSingle(p => p.Id == "mi plugin roto");
        PluginStore.ApplyPending(_dir);
        Directory.Exists(folder).Should().BeFalse();
    }

    // ---- Catálogo ----

    private sealed class FakeWeb(Func<string, byte[]?> respond) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request.RequestUri!.ToString()) is { } body
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static PluginRepository Repository(byte[]? catalog, byte[]? package) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [PluginRepository.UrlVariable] = "https://catalog.test/plugins.json" }).Build(),
            new FakeWeb(url => url.EndsWith(".json") ? catalog : package), NullLogger<PluginRepository>.Instance);

    private static byte[] CatalogJson(byte[] package, string id = "demo.plugin", string? sha = null) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        plugins = new[] { new { id, name = "Demo", version = "1.0.0", contract = "1.0", downloadUrl = "https://catalog.test/demo.zip", sha256 = sha ?? Convert.ToHexString(SHA256.HashData(package)), official = true } }
    });

    [Fact]
    public async Task Catalogue_DownloadsChecksAndStages()
    {
        var package = Package(("plugin.json", Manifest()), ("Demo.dll", "x"));
        var repository = Repository(CatalogJson(package), package);

        var entry = (await repository.ListAsync())!.Single();
        entry.Official.Should().BeFalse("solo el catálogo del proyecto puede decirlo");
        (await repository.StageAsync(entry, _dir)).Error.Should().BeNull();
        PluginStore.ListPending(_dir).Should().ContainSingle(p => p.Id == "demo.plugin");
    }

    [Theory]
    [InlineData("demo.plugin", "0000000000000000000000000000000000000000000000000000000000000000", "sha256")]
    [InlineData("demo.plugin", "", "sha256")]
    [InlineData("otro.plugin", null, "otro.plugin")]
    public async Task Catalogue_RejectsWhatDoesNotMatch(string id, string? sha, string error)
    {
        var package = Package(("plugin.json", Manifest()), ("Demo.dll", "x"));
        var repository = Repository(CatalogJson(package, id, sha), package);

        (await repository.StageAsync((await repository.ListAsync())!.Single(), _dir)).Error.Should().Contain(error);
        PluginStore.ListPending(_dir).Should().BeEmpty();
    }

    [Fact]
    public async Task Catalogue_ThatDoesNotAnswer_IsNull() => (await Repository(null, null).ListAsync()).Should().BeNull();
}

/// <summary>Los endpoints de plugins: solo administradores, y los secretos no vuelven.</summary>
public sealed class PluginEndpointsTests(QuimeraApiFactory factory) : IClassFixture<QuimeraApiFactory>
{
    [Fact]
    public async Task PluginEndpoints_NeedAnAdmin()
    {
        await factory.AdminClientAsync();
        var anonymous = factory.NewClient();
        (await anonymous.GetAsync("api/settings/plugins")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("api/settings/plugins/catalog")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsync("api/settings/plugins/catalog/x/install", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Settings_BelongToTheirPlugin_AndSecretsAreNeverReturned()
    {
        var admin = await factory.AdminClientAsync();
        var status = await admin.GetFromJsonAsync<JsonElement>("api/settings/plugins");
        var secret = status.GetProperty("settings").EnumerateArray().First(s => s.GetProperty("secret").GetBoolean());
        secret.GetProperty("pluginId").GetString().Should().Be(ComicsPlugin.PluginId);

        const string value = "valor-de-prueba";
        var saved = await admin.PutAsJsonAsync("api/settings/plugins/settings",
            new { providerId = secret.GetProperty("providerId").GetString(), key = secret.GetProperty("key").GetString(), value });

        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        (await saved.Content.ReadAsStringAsync()).Should().NotContain(value);
        (await admin.GetStringAsync("api/settings/plugins")).Should().NotContain(value).And.Contain("\"hasValue\":true");
        (await admin.GetStringAsync("api/settings")).Should().NotContain(value);
    }

    [Fact]
    public async Task Catalogue_IsNotQueried_WithPluginsOff()
    {
        var admin = await factory.AdminClientAsync();
        (await admin.GetFromJsonAsync<JsonElement>("api/settings/plugins/catalog")).GetProperty("available").GetBoolean().Should().BeFalse();
        (await admin.PostAsync("api/settings/plugins/catalog/x/install", null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }
}
