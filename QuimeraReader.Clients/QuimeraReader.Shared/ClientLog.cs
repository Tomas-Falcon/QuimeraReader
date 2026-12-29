using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace QuimeraReader.Shared;

/// <summary>
/// Registro de las excepciones que la app aguanta sin avisar al usuario (adr/0004). Es estático porque muchas salen en
/// clases sin inyección (cachés en disco, modelos). Nunca lanza.
/// </summary>
public static class ClientLog
{
    private static ILogger? _logger;

    /// <summary>Cada app lo llama una vez al arrancar; sin llamarlo (tests) no se registra nada.</summary>
    public static void Initialize(ILoggerFactory factory) => _logger = factory.CreateLogger("QuimeraReader.Client");

    /// <summary><paramref name="context"/> dice qué falló, sin tokens, contraseñas ni contenido del usuario.</summary>
    public static void Swallowed(Exception exception, string context, [CallerMemberName] string member = "")
    {
        try { _logger?.Log(LevelFor(exception), exception, "{Context} ({Member})", context, member); }
        catch { /* si falla el propio registro no queda dónde contarlo */ }
    }

    /// <summary>Cancelaciones, página cerrada y servidor sin conexión son normales; lo demás merece mirarse.</summary>
    public static LogLevel LevelFor(Exception exception) => exception switch
    {
        OperationCanceledException or JSDisconnectedException or ObjectDisposedException => LogLevel.Debug,
        HttpRequestException { StatusCode: null } => LogLevel.Debug,
        _ => LogLevel.Warning
    };
}
