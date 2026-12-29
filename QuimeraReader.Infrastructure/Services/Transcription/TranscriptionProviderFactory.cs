using Microsoft.EntityFrameworkCore;

namespace QuimeraReader.Infrastructure.Services.Transcription;

public static class TranscriptionSettings
{
    public const string Mode = "WhisperMode";
    public const string ExternalMode = "ExternalApi";
    public const string LocalModelPath = "WhisperModelPath";
    public const string Endpoint = "OpenAIEndpoint";
    public const string ApiKey = "OpenAIApiKey";
    public const string Model = "OpenAITranscriptionModel";
}

/// <summary>Crea el proveedor elegido en Ajustes. Lee los ajustes cada vez: un cambio vale para el siguiente libro sin reiniciar.</summary>
public class TranscriptionProviderFactory(AppDbContext dbContext, IHttpClientFactory httpClients)
{
    public const string HttpClientName = "transcription";

    public virtual async Task<ITranscriptionProvider> CreateAsync(CancellationToken cancellationToken = default)
    {
        string[] keys = [TranscriptionSettings.Mode, TranscriptionSettings.LocalModelPath, TranscriptionSettings.Endpoint, TranscriptionSettings.ApiKey, TranscriptionSettings.Model];
        var settings = await dbContext.SystemSettings.AsNoTracking().Where(s => keys.Contains(s.Key))
            .ToDictionaryAsync(s => s.Key, s => s.Value?.Trim() ?? "", cancellationToken);
        string Get(string key) => settings.GetValueOrDefault(key, "");

        if (Get(TranscriptionSettings.Mode) == TranscriptionSettings.ExternalMode)
            return new OpenAiCompatibleProvider(httpClients.CreateClient(HttpClientName),
                ReadExternal(Get(TranscriptionSettings.Endpoint), Get(TranscriptionSettings.ApiKey), Get(TranscriptionSettings.Model)));

        var modelPath = Get(TranscriptionSettings.LocalModelPath);
        if (modelPath.Length == 0) modelPath = "ggml-base.bin";
        if (!File.Exists(modelPath))
            throw new TranscriptionException(TranscriptionErrors.ModelMissing, $"El modelo de Whisper no fue encontrado en la ruta: {modelPath}.");
        return new LocalWhisperProvider(modelPath);
    }

    public static ExternalTranscriptionOptions ReadExternal(string endpoint, string apiKey, string model)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
            throw new TranscriptionException(TranscriptionErrors.NotConfigured, "Falta la URL de la API de transcripción o no empieza por http:// o https://.");
        if (model.Length == 0)
            throw new TranscriptionException(TranscriptionErrors.NotConfigured, "Falta el nombre del modelo de transcripción.");
        // Un salto de línea o un carácter raro haría fallar la cabecera con un mensaje que incluye la clave
        if (apiKey.Any(c => c is <= ' ' or > '~'))
            throw new TranscriptionException(TranscriptionErrors.NotConfigured, "La clave de la API tiene espacios o caracteres no válidos.");

        const string path = "/audio/transcriptions";
        var builder = new UriBuilder(url);
        var basePath = builder.Path.TrimEnd('/');
        builder.Path = basePath.EndsWith(path, StringComparison.OrdinalIgnoreCase) ? basePath : basePath + path;
        return new ExternalTranscriptionOptions(builder.Uri, apiKey.Length == 0 ? null : apiKey, model);
    }
}
