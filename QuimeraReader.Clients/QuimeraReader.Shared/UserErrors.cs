using QuimeraReader.Shared.Interfaces;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Shared;

public static class UserErrors
{
    /// <summary>Registra el error y devuelve qué decirle al usuario: nunca el texto técnico de la excepción (adr/0004).</summary>
    public static string ReportError(this ITranslationService translation, Exception exception)
    {
        ClientLog.Swallowed(exception, "Error enseñado al usuario");
        return exception switch
        {
            // Lleva el motivo que escribió el servidor para quien usa la app
            PluginActionException => exception.Message,
            HttpRequestException { StatusCode: null } or OperationCanceledException => translation["Auth_ServerUnreachable"],
            _ => translation["Auth_Error"]
        };
    }
}
