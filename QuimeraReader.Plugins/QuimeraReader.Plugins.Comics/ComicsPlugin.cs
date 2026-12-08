using Microsoft.Extensions.DependencyInjection;

namespace QuimeraReader.Plugins.Comics;

/// <summary>
/// Plugin de cómics y manga. Todo lo que aporta al servidor es un formato de libro: el escáner, la subida, la portada,
/// los metadatos y el servicio de páginas salen de ahí sin tocar el núcleo.
/// </summary>
public sealed class ComicsPlugin : IQuimeraPlugin
{
    public const string PluginId = "quimera.comics";

    public string Id => PluginId;

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IBookFormatHandler>(new ComicBookFormatHandler());
    }
}
