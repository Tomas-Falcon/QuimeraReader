using Microsoft.Extensions.Configuration;

namespace QuimeraReader.API.Plugins;

/// <summary>
/// Interruptores de plugins leídos de las variables de entorno (adr/0002).
/// QUIMERA_PLUGINS habilita los plugins; QUIMERA_PLUGINS_DEV, que solo cuenta si la anterior está activa,
/// muestra en Ajustes el interruptor «Permitir plugins sin firmar».
/// </summary>
public sealed record PluginOptions(bool Enabled, bool DevMode)
{
    public const string EnabledVariable = "QUIMERA_PLUGINS";
    public const string DevVariable = "QUIMERA_PLUGINS_DEV";

    /// <summary>Clave en SystemSettings del interruptor «Permitir plugins sin firmar».</summary>
    public const string AllowUnsignedSettingKey = "Plugins_AllowUnsigned";

    /// <summary>Carpeta donde vivirán los plugins instalados (fase 4).</summary>
    public const string DefaultDirectory = "/config/plugins";

    public static PluginOptions FromConfiguration(IConfiguration configuration)
    {
        var enabled = IsOn(configuration[EnabledVariable]);
        var dev = enabled && IsOn(configuration[DevVariable]);
        return new PluginOptions(enabled, dev);
    }

    /// <summary>Acepta true/1/yes/on/enabled (sin distinguir mayúsculas); cualquier otra cosa es false.</summary>
    public static bool IsOn(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "true" or "1" or "yes" or "on" or "enabled" => true,
        _ => false,
    };

    /// <summary>Si QUIMERA_PLUGINS_DEV se pidió pero no cuenta porque falta QUIMERA_PLUGINS.</summary>
    public static bool DevIgnored(IConfiguration configuration) =>
        IsOn(configuration[DevVariable]) && !IsOn(configuration[EnabledVariable]);
}
