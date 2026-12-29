namespace QuimeraReader.Infrastructure.Services.Transcription;

/// <summary>Un segmento transcrito. Start y End en segundos desde el principio del audio recibido.</summary>
public sealed record TranscriptSegment(double Start, double End, string Text);

/// <summary>Convierte voz en texto con tiempos (Whisper local o una API externa).</summary>
public interface ITranscriptionProvider : IDisposable
{
    /// <summary>Transcribe un WAV PCM de 16 bits. Lanza <see cref="TranscriptionException"/> con un motivo claro si no se puede.</summary>
    IAsyncEnumerable<TranscriptSegment> TranscribeAsync(string wavPath, CancellationToken cancellationToken = default);
}

/// <summary>Motivos de fallo que las apps saben traducir (claves Whisper_Error_*).</summary>
public static class TranscriptionErrors
{
    public const string NotConfigured = "not_configured";
    public const string ModelMissing = "model_missing";
    public const string Unauthorized = "unauthorized";
    public const string NotFound = "not_found";
    public const string TooLarge = "too_large";
    public const string RateLimited = "rate_limited";
    public const string Timeout = "timeout";
    public const string Unreachable = "unreachable";
    public const string Server = "server";
    public const string Rejected = "rejected";
    public const string InvalidResponse = "invalid_response";
    public const string NoTimestamps = "no_timestamps";
    /// <summary>Todo lo que no es de la transcripción en sí (FFmpeg, archivos que faltan…).</summary>
    public const string Other = "other";
}

public sealed class TranscriptionException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
