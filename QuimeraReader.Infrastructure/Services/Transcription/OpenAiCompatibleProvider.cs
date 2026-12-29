using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace QuimeraReader.Infrastructure.Services.Transcription;

public sealed record ExternalTranscriptionOptions(Uri TranscriptionsUrl, string? ApiKey, string Model)
{
    // 10 minutos de WAV a 16 kHz mono son 19 MB: por debajo del límite de 25 MB de OpenAI, y WAV lo aceptan todos los servidores
    public TimeSpan PieceDuration { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan CutSearchWindow { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);
    public int MaxAttempts { get; init; } = 4;
}

/// <summary>
/// Cualquier servidor con <c>POST /audio/transcriptions</c> como el de OpenAI. Pide verbose_json (los tiempos por
/// segmento vienen de serie, sin timestamp_granularities, que Ollama no admite) y suma a cada trozo su posición.
/// </summary>
public sealed class OpenAiCompatibleProvider(HttpClient http, ExternalTranscriptionOptions options) : ITranscriptionProvider
{
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(2);

    public async IAsyncEnumerable<TranscriptSegment> TranscribeAsync(string wavPath, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var piece in WavPieces.SplitAsync(wavPath, options.PieceDuration, options.CutSearchWindow, cancellationToken))
        {
            foreach (var segment in Parse(await SendAsync(piece.Wav, cancellationToken)))
            {
                // Whisper a veces se pasa del final del audio: sin recortar, se solaparía con el trozo siguiente
                var start = Math.Clamp(segment.Start, 0, piece.Duration);
                var end = Math.Clamp(segment.End, start, piece.Duration);
                yield return new TranscriptSegment(Math.Round(piece.Offset + start, 3), Math.Round(piece.Offset + end, 3), segment.Text);
            }
        }
    }

    private async Task<string> SendAsync(byte[] wav, CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            TranscriptionException error;
            bool retry;
            TimeSpan? wait = null;
            try
            {
                using var request = BuildRequest(wav);
                using var response = await http.SendAsync(request, cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (response.IsSuccessStatusCode) return body;
                (error, retry) = Describe(response.StatusCode, body);
                wait = response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Repetirlo solo sumaría otra espera igual de larga
                throw new TranscriptionException(TranscriptionErrors.Timeout, $"La API de transcripción no respondió en {http.Timeout.TotalMinutes:0.##} min.");
            }
            catch (HttpRequestException ex)
            {
                error = new TranscriptionException(TranscriptionErrors.Unreachable, $"No se pudo conectar con {options.TranscriptionsUrl.Host}: {Clean(ex.Message)}");
                retry = true;
            }

            if (!retry || attempt >= options.MaxAttempts) throw error;
            var delay = wait is { } w && w > TimeSpan.Zero ? w : options.RetryDelay * Math.Pow(2, attempt - 1);
            await Task.Delay(delay < MaxRetryDelay ? delay : MaxRetryDelay, cancellationToken);
        }
    }

    private HttpRequestMessage BuildRequest(byte[] wav)
    {
        var file = new ByteArrayContent(wav);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        var request = new HttpRequestMessage(HttpMethod.Post, options.TranscriptionsUrl)
        {
            Content = new MultipartFormDataContent
            {
                { file, "file", "audio.wav" },
                { new StringContent(options.Model), "model" },
                { new StringContent("verbose_json"), "response_format" }
            }
        };
        if (!string.IsNullOrEmpty(options.ApiKey)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        return request;
    }

    private (TranscriptionException Error, bool Retry) Describe(HttpStatusCode status, string body)
    {
        int code = (int)status;
        var detail = $"HTTP {code}{(ErrorText(body) is { Length: > 0 } text ? $": {text}" : "")}";
        // Sin saldo también es un 429, pero esperar no lo arregla
        bool noQuota = body.Contains("insufficient_quota", StringComparison.OrdinalIgnoreCase);
        return code switch
        {
            401 or 403 => (new(TranscriptionErrors.Unauthorized, detail), false),
            404 => (new(TranscriptionErrors.NotFound, detail), false),
            413 => (new(TranscriptionErrors.TooLarge, detail), false),
            429 => (new(TranscriptionErrors.RateLimited, detail), !noQuota),
            408 or >= 500 => (new(TranscriptionErrors.Server, detail), true),
            _ => (new(TranscriptionErrors.Rejected, detail), false)
        };
    }

    // {"error": {"message": "…"}}, {"error": "…"} o texto suelto
    private string ErrorText(string body)
    {
        var text = body;
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message)) error = message;
                text = error.ToString();
            }
        }
        catch (JsonException) { }
        return Clean(text);
    }

    // El mensaje acaba en el log y en la interfaz: un servidor que repita la clave no debe filtrarla
    private string Clean(string text)
    {
        if (!string.IsNullOrEmpty(options.ApiKey)) text = text.Replace(options.ApiKey, "***");
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length > 300 ? text[..300] + "…" : text;
    }

    private List<TranscriptSegment> Parse(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw NotATranscription();

            var result = new List<TranscriptSegment>();
            if (root.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array)
            {
                foreach (var segment in segments.EnumerateArray())
                {
                    if (segment.ValueKind != JsonValueKind.Object) throw NotATranscription();
                    var text = Text(segment);
                    if (text.Length == 0) continue;
                    if (Seconds(segment, "start") is not { } start || Seconds(segment, "end") is not { } end) throw NoTimestamps();
                    result.Add(new TranscriptSegment(start, end, text));
                }
                if (result.Count > 0 && result.All(s => s.End <= 0)) throw NoTimestamps();
            }
            else if (!root.TryGetProperty("text", out _)) throw NotATranscription();

            // Un trozo sin voz no trae texto ni segmentos: es válido
            if (result.Count == 0 && Text(root).Length > 0) throw NoTimestamps();
            return result;
        }
        catch (JsonException)
        {
            throw NotATranscription();
        }
    }

    private static string Text(JsonElement element) =>
        element.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString()!.Trim() : "";

    private static double? Seconds(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    private TranscriptionException NoTimestamps() => new(TranscriptionErrors.NoTimestamps, $"El modelo «{options.Model}» no devolvió segmentos con tiempos (verbose_json).");
    private TranscriptionException NotATranscription() => new(TranscriptionErrors.InvalidResponse, $"{options.TranscriptionsUrl.Host} no devolvió una transcripción en JSON.");

    public void Dispose() => http.Dispose();
}
