using Microsoft.Extensions.DependencyInjection;

namespace QuimeraReader.Plugins;

/// <summary>
/// Punto de entrada de un plugin de servidor. El cargador crea una instancia (constructor sin parámetros) de la única
/// clase pública del ensamblado que lo implementa y llama a <see cref="ConfigureServices"/> antes de arrancar el
/// servidor: el plugin registra ahí lo que aporta (por ejemplo, un <see cref="IBookFormatHandler"/>).
/// </summary>
public interface IQuimeraPlugin
{
    /// <summary>Identificador estable, el mismo que el "id" de plugin.json (p. ej. "quimera.comics").</summary>
    string Id { get; }

    /// <summary>Registra los servicios del plugin en el contenedor del servidor.</summary>
    void ConfigureServices(IServiceCollection services);
}
