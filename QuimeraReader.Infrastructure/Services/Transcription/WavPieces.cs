using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

namespace QuimeraReader.Infrastructure.Services.Transcription;

/// <summary>Un trozo de audio como WAV completo, con su posición dentro del original (segundos).</summary>
public sealed record WavPiece(byte[] Wav, double Offset, double Duration);

/// <summary>
/// Corta un WAV PCM de 16 bits en trozos con su propia cabecera. El corte es exacto a la muestra y se busca en el
/// punto más silencioso del final de cada trozo, para no partir palabras.
/// </summary>
public static class WavPieces
{
    private const int HeaderSize = 44;

    public static async IAsyncEnumerable<WavPiece> SplitAsync(string path, TimeSpan maxDuration, TimeSpan searchWindow,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var file = File.OpenRead(path);
        var (channels, sampleRate, dataStart, dataLength) = ReadFormat(file);
        int frame = channels * 2;
        int pieceBytes = checked((int)(maxDuration.TotalSeconds * sampleRate) * frame);
        int searchBytes = (int)(searchWindow.TotalSeconds * sampleRate) * frame;

        long position = 0;
        while (position < dataLength)
        {
            int length = (int)Math.Min(pieceBytes, dataLength - position);
            var wav = new byte[HeaderSize + length];
            file.Position = dataStart + position;
            await file.ReadExactlyAsync(wav.AsMemory(HeaderSize, length), cancellationToken);

            if (position + length < dataLength)
            {
                length = QuietestCut(wav.AsSpan(HeaderSize, length), searchBytes, sampleRate / 5 * frame, frame);
                Array.Resize(ref wav, HeaderSize + length);
            }
            WriteHeader(wav, channels, sampleRate, length);

            double bytesPerSecond = sampleRate * (double)frame;
            yield return new WavPiece(wav, position / bytesPerSecond, length / bytesPerSecond);
            position += length;
        }
    }

    // Centro del bloque (200 ms) con menos energía dentro de la ventana final
    private static int QuietestCut(ReadOnlySpan<byte> pcm, int searchBytes, int blockBytes, int frame)
    {
        int best = pcm.Length;
        double bestEnergy = double.MaxValue;
        for (int end = pcm.Length; end - blockBytes > 0 && end - blockBytes >= pcm.Length - searchBytes; end -= blockBytes)
        {
            double energy = 0;
            var block = pcm.Slice(end - blockBytes, blockBytes);
            for (int i = 0; i + 1 < block.Length; i += 2)
            {
                double sample = BinaryPrimitives.ReadInt16LittleEndian(block[i..]);
                energy += sample * sample;
            }
            if (energy >= bestEnergy) continue;
            bestEnergy = energy;
            best = end - blockBytes / 2 / frame * frame;
        }
        return best;
    }

    private static (int Channels, int SampleRate, long DataStart, long DataLength) ReadFormat(FileStream file)
    {
        Span<byte> buffer = stackalloc byte[16];
        if (file.Length < 12) throw Invalid();
        file.ReadExactly(buffer[..12]);
        if (Encoding.ASCII.GetString(buffer[..4]) != "RIFF" || Encoding.ASCII.GetString(buffer.Slice(8, 4)) != "WAVE") throw Invalid();

        int channels = 0, sampleRate = 0;
        while (file.Position + 8 <= file.Length)
        {
            file.ReadExactly(buffer[..8]);
            var id = Encoding.ASCII.GetString(buffer[..4]);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(buffer[4..]);
            long start = file.Position;
            if (id == "fmt " && size >= 16)
            {
                file.ReadExactly(buffer);
                channels = BinaryPrimitives.ReadInt16LittleEndian(buffer[2..]);
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(buffer[4..]);
                if (channels < 1 || sampleRate < 1 || BinaryPrimitives.ReadInt16LittleEndian(buffer[14..]) != 16) throw Invalid();
            }
            else if (id == "data")
            {
                if (channels == 0) throw Invalid();
                // Si FFmpeg no pudo escribir el tamaño real, vale lo que haya en el archivo
                long length = Math.Min(size, file.Length - start);
                return (channels, sampleRate, start, length - length % (channels * 2));
            }
            file.Position = start + size + size % 2;
        }
        throw Invalid();
    }

    private static TranscriptionException Invalid() => new(TranscriptionErrors.Other, "El audio convertido no es un WAV PCM de 16 bits válido.");

    private static void WriteHeader(Span<byte> wav, int channels, int sampleRate, int dataLength)
    {
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav[4..], 36 + dataLength);
        "WAVEfmt "u8.CopyTo(wav[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(wav[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav[22..], (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(wav[24..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav[28..], sampleRate * channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav[32..], (short)(channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(wav[34..], 16);
        "data"u8.CopyTo(wav[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(wav[40..], dataLength);
    }
}
