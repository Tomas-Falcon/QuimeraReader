using System.Diagnostics;

namespace QuimeraReader.Infrastructure.Services.Transcription;

/// <summary>Convierte cualquier audio al WAV de 16 kHz mono que esperan los proveedores de transcripción.</summary>
public class AudioConverter
{
    public virtual async Task ToWavAsync(string source, string wavPath, TimeSpan? maxDuration = null, CancellationToken cancellationToken = default)
    {
        var info = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            // ArgumentList escapa cada argumento: un nombre de archivo con comillas no puede inyectar opciones de FFmpeg
            ArgumentList = { "-nostdin", "-i", source },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (maxDuration is { } max)
        {
            info.ArgumentList.Add("-t");
            info.ArgumentList.Add(((int)max.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        foreach (var arg in new[] { "-ar", "16000", "-ac", "1", "-c:a", "pcm_s16le", "-y", wavPath }) info.ArgumentList.Add(arg);

        using var process = Process.Start(info) ?? throw new TranscriptionException(TranscriptionErrors.Other, "No se pudo iniciar FFmpeg.");
        var stdOut = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stdErr = process.StandardError.ReadToEndAsync(cancellationToken);
        await Task.WhenAll(stdOut, stdErr, process.WaitForExitAsync(cancellationToken));

        if (process.ExitCode != 0)
        {
            var lastError = (await stdErr).Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
            throw new TranscriptionException(TranscriptionErrors.Other, $"FFmpeg falló al convertir «{Path.GetFileName(source)}» (código {process.ExitCode}): {lastError}");
        }
        if (!File.Exists(wavPath) || new FileInfo(wavPath).Length < 1024)
            throw new TranscriptionException(TranscriptionErrors.Other, $"FFmpeg no pudo convertir «{Path.GetFileName(source)}» (archivo corrupto o formato no soportado).");
    }
}
