using System.Reflection;

namespace QuimeraReader.Shared.Helpers;

/// <summary>
/// Versiona las rutas de los módulos JS de Shared (los de <c>_content/</c> no llevan huella),
/// para que un navegador con una copia vieja en caché no mezcle JS antiguo con el .NET nuevo
/// tras un despliegue.
/// </summary>
public static class AssetVersion
{
    public static readonly string Value = Compute();

    public static string SharedModule(string fileName) =>
        $"./_content/QuimeraReader.Shared/{fileName}?v={Value}";

    private static string Compute()
    {
        var info = typeof(AssetVersion).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var raw = string.IsNullOrWhiteSpace(info)
            ? typeof(AssetVersion).Assembly.GetName().Version?.ToString() ?? "1"
            : info;
        return Uri.EscapeDataString(raw);
    }
}
