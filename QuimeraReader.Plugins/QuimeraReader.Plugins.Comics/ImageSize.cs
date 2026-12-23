using System.Buffers.Binary;

namespace QuimeraReader.Plugins.Comics;

/// <summary>Ancho y alto de una imagen leyendo solo su cabecera, sin decodificarla (JPEG, PNG, GIF, WebP y BMP).</summary>
public static class ImageSize
{
    /// <summary>Bytes del principio que bastan casi siempre: un JPEG puede llevar EXIF y perfil de color delante.</summary>
    public const int HeaderBytes = 256 * 1024;

    /// <returns>null si no se reconoce el formato o el dato no está en los bytes recibidos.</returns>
    public static (int Width, int Height)? Read(ReadOnlySpan<byte> d)
    {
        (int Width, int Height)? size = null;
        if (d.Length >= 24 && d[..8].SequenceEqual<byte>([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
            size = (BinaryPrimitives.ReadInt32BigEndian(d[16..]), BinaryPrimitives.ReadInt32BigEndian(d[20..]));
        else if (d.Length >= 10 && d[..3].SequenceEqual("GIF"u8))
            size = (BinaryPrimitives.ReadUInt16LittleEndian(d[6..]), BinaryPrimitives.ReadUInt16LittleEndian(d[8..]));
        else if (d.Length >= 26 && d[..2].SequenceEqual("BM"u8))
            // El alto negativo indica que las filas van de arriba abajo
            size = (BinaryPrimitives.ReadInt32LittleEndian(d[18..]), Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(d[22..])) is var h and <= int.MaxValue ? (int)h : 0);
        else if (d.Length >= 30 && d[..4].SequenceEqual("RIFF"u8) && d[8..12].SequenceEqual("WEBP"u8))
            size = WebP(d);
        else if (d.Length >= 4 && d[0] == 0xFF && d[1] == 0xD8)
            size = Jpeg(d);
        return size is { Width: > 0, Height: > 0 } ? size : null;
    }

    private static (int, int)? WebP(ReadOnlySpan<byte> d)
    {
        var kind = d[12..16];
        if (kind.SequenceEqual("VP8X"u8))
            return (1 + (d[24] | d[25] << 8 | d[26] << 16), 1 + (d[27] | d[28] << 8 | d[29] << 16));
        if (kind.SequenceEqual("VP8L"u8))
        {
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(d[21..]);
            return ((int)(bits & 0x3FFF) + 1, (int)(bits >> 14 & 0x3FFF) + 1);
        }
        if (kind.SequenceEqual("VP8 "u8))
            return (BinaryPrimitives.ReadUInt16LittleEndian(d[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(d[28..]) & 0x3FFF);
        return null;
    }

    private static (int, int)? Jpeg(ReadOnlySpan<byte> d)
    {
        var i = 2;
        while (i + 9 <= d.Length)
        {
            if (d[i] != 0xFF) return null;
            var marker = d[i + 1];
            if (marker == 0xFF) { i++; continue; }                                  // relleno
            if (marker is 0x01 or >= 0xD0 and <= 0xD8) { i += 2; continue; }        // marcas sin contenido
            if (marker is 0xD9 or 0xDA) return null;                                // fin o datos sin haber visto el tamaño
            // SOF0-SOF15 menos DHT (C4), JPG (C8) y DAC (CC)
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                return (BinaryPrimitives.ReadUInt16BigEndian(d[(i + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(d[(i + 5)..]));
            i += 2 + BinaryPrimitives.ReadUInt16BigEndian(d[(i + 2)..]);
        }
        return null;
    }
}
