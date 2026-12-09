using Microsoft.Extensions.DependencyInjection;
using QuimeraReader.API.Plugins;
using QuimeraReader.Infrastructure.Services;
using QuimeraReader.Plugins;
using QuimeraReader.Plugins.Comics;

namespace QuimeraReader.Tests.Plugins;

public sealed class PluginLoaderTests : IDisposable
{
    private readonly string _dir = ComicTestFiles.TempDir("qr-plugins-");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private const string ValidManifest = """
        { "id": "demo.formato", "name": "Demo", "author": "Yo", "version": "1.0.0", "contract": "1.0", "assembly": "Demo.dll" }
        """;

    private string PluginFolder(string name, string manifest)
    {
        var folder = Path.Combine(_dir, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "plugin.json"), manifest);
        return folder;
    }

    [Fact]
    public void BundledComicsPlugin_IsAlwaysRegistered_EvenWithPluginsDisabled()
    {
        var services = new ServiceCollection();

        var catalog = PluginLoader.Register(services, new PluginOptions(Enabled: false, DevMode: false), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), Path.Combine(_dir, "no.db"));

        catalog.Plugins.Should().ContainSingle(p => p.Id == ComicsPlugin.PluginId && p.Loaded && p.Source == "bundled" && p.Name == "Cómics y manga" && p.Official);
        catalog.Plugins[0].Id.Should().Be(ComicsPlugin.PluginId, "los oficiales van primero");
        using var provider = services.BuildServiceProvider();
        var registry = new BookFormatRegistry(provider.GetServices<IBookFormatHandler>());
        registry.Find("x.cbz")!.FormatId.Should().Be("comic");
        registry.Find("x.CBR").Should().NotBeNull();
        registry.Find("x.epub").Should().BeNull();
    }

    [Fact]
    public void ExternalPlugins_AreNotLoaded_WithoutAllowUnsigned()
    {
        PluginFolder("demo", ValidManifest);

        var results = PluginLoader.LoadExternal(new ServiceCollection(), _dir, allowUnsigned: false, new HashSet<string>()).ToList();

        results.Should().ContainSingle(r => r.Id == "demo.formato" && !r.Loaded && !r.Official && r.Error!.Contains("sin firmar"));
    }

    [Fact]
    public void InvalidOrIncompatibleManifests_AreReported_NotLoaded()
    {
        PluginFolder("a-roto", "{ esto no es json");
        PluginFolder("b-futuro", ValidManifest.Replace("\"1.0\"", "\"2.0\""));
        PluginFolder("c-ruta", ValidManifest.Replace("Demo.dll", "../fuera.dll"));
        PluginFolder("d-repetido", ValidManifest.Replace("demo.formato", ComicsPlugin.PluginId));

        var results = PluginLoader.LoadExternal(new ServiceCollection(), _dir, allowUnsigned: true, new HashSet<string> { ComicsPlugin.PluginId }).ToList();

        results.Should().HaveCount(4).And.OnlyContain(r => !r.Loaded);
        results[0].Error.Should().Contain("plugin.json no válido");
        results[1].Error.Should().Contain("contrato");
        results[2].Error.Should().Contain("assembly");
        results[3].Error.Should().Contain("ya hay un plugin");
    }

    [Fact]
    public void MissingAssembly_IsReported()
    {
        PluginFolder("demo", ValidManifest);

        var result = PluginLoader.LoadExternal(new ServiceCollection(), _dir, allowUnsigned: true, new HashSet<string>()).Single();

        result.Loaded.Should().BeFalse();
        result.Error.Should().Contain("Demo.dll");
    }

    [Fact]
    public void ExternalPlugin_IsLoadedInItsOwnContext_AndRegistersItsServices()
    {
        // El plugin de cómics empaquetado como externo: su .dll, sus dependencias y su plugin.json en una carpeta
        var m = PluginLoader.EmbeddedManifest(typeof(ComicsPlugin).Assembly)!;
        var folder = PluginFolder("comics", System.Text.Json.JsonSerializer.Serialize(m with { Id = "demo.comics" }));
        foreach (var dll in new[] { typeof(ComicsPlugin).Assembly.Location, typeof(SharpCompress.Archives.ArchiveFactory).Assembly.Location })
            File.Copy(dll, Path.Combine(folder, Path.GetFileName(dll)));
        var services = new ServiceCollection();

        var result = PluginLoader.LoadExternal(services, _dir, allowUnsigned: true, new HashSet<string>()).Single();

        // El id de la clase y el de plugin.json no coinciden (lo cambiamos a propósito): se rechaza
        result.Loaded.Should().BeFalse();
        result.Error.Should().Contain("quimera.comics");

        // Con el id correcto se carga en su AssemblyLoadContext y el formato queda registrado
        File.WriteAllText(Path.Combine(folder, "plugin.json"), System.Text.Json.JsonSerializer.Serialize(m));
        result = PluginLoader.LoadExternal(services, _dir, allowUnsigned: true, new HashSet<string>()).Single();
        result.Loaded.Should().BeTrue(result.Error);

        using var provider = services.BuildServiceProvider();
        var handler = provider.GetServices<IBookFormatHandler>().Should().ContainSingle().Subject;
        handler.FormatId.Should().Be("comic");
        handler.GetType().Assembly.Should().NotBeSameAs(typeof(ComicsPlugin).Assembly, "cada plugin externo va en su propio contexto");
    }

    [Theory]
    [InlineData("1.0", true)]
    [InlineData("1", true)]
    [InlineData("1.5", false)]
    [InlineData("2.0", false)]
    [InlineData("0.9", false)]
    [InlineData("", false)]
    [InlineData("abc", false)]
    public void Contract_Compatibility(string required, bool compatible) =>
        PluginContract.IsCompatible(required).Should().Be(compatible);

    [Fact]
    public void Registry_FirstPluginWins_ForASharedExtension()
    {
        var first = new ComicBookFormatHandler();
        var registry = new BookFormatRegistry([first, new ComicBookFormatHandler()]);

        registry.Find("a.cbz").Should().BeSameAs(first);
        registry.IsBookFile("a.EPUB").Should().BeTrue();
        registry.IsBookFile("a.pdf").Should().BeFalse();
        registry.FormatOf("a.epub").Should().Be("epub");
        registry.ReaderOf("a.cb7").Should().Be("pages");
        registry.ReaderOf(null).Should().Be("epub");
    }
}
