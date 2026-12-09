using Microsoft.Extensions.DependencyInjection;

namespace QuimeraReader.Plugins.Comics;

/// <summary>
/// Plugin de cómics y manga. Aporta al servidor un formato de libro (el escáner, la subida, la portada, los metadatos del
/// archivo y el servicio de páginas) y sus propios proveedores de metadatos en internet, sin tocar el núcleo.
/// </summary>
public sealed class ComicsPlugin : IQuimeraPlugin
{
    public const string PluginId = "quimera.comics";

    public string Id => PluginId;

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IBookFormatHandler>(new ComicBookFormatHandler());

        // Metadatos en internet para lo que no trae el archivo, en este orden: manga/manhwa primero (sin clave) y
        // Comic Vine para el cómic occidental (solo si el administrador puso su clave)
        services.AddSingleton<IBookMetadataProvider>(new Metadata.AniListProvider());
        services.AddSingleton<IBookMetadataProvider>(new Metadata.MangaDexProvider());
        services.AddSingleton<IBookMetadataProvider>(new Metadata.ComicVineProvider());
    }
}
