using System.Runtime.CompilerServices;
using Whisper.net;

namespace QuimeraReader.Infrastructure.Services.Transcription;

/// <summary>Whisper.net dentro del propio servidor. El modelo se carga una vez y sirve para todas las pistas.</summary>
public sealed class LocalWhisperProvider(string modelPath) : ITranscriptionProvider
{
    private WhisperFactory? _factory;

    public async IAsyncEnumerable<TranscriptSegment> TranscribeAsync(string wavPath, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        _factory ??= WhisperFactory.FromPath(modelPath);
        using var processor = _factory.CreateBuilder().WithLanguage("auto").Build();
        using var stream = File.OpenRead(wavPath);
        await foreach (var result in processor.ProcessAsync(stream, cancellationToken).WithCancellation(cancellationToken))
        {
            var text = (result.Text ?? string.Empty).Trim();
            if (text.Length > 0) yield return new TranscriptSegment(result.Start.TotalSeconds, result.End.TotalSeconds, text);
        }
    }

    public void Dispose() => _factory?.Dispose();
}
