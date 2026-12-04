namespace QuimeraReader.Mobile.Platforms.Android;

/// <summary>
/// Cuerpo de una respuesta interceptada del WebView que empieza en el byte <c>virtualStart</c> del recurso.
///
/// El WebView de Android (Chromium) aplica él mismo la cabecera Range de la petición sobre el InputStream que se le da:
/// calcula el tamaño con available(), salta con skip() hasta el inicio del tramo pedido y añade Content-Length.
/// Por eso el stream se presenta como si empezara en el byte 0 del archivo: los primeros <c>virtualStart</c> bytes son
/// "virtuales" (solo se pueden saltar) y available() devuelve el final del tramo + 1. Así el salto de Chromium cae
/// justo donde empiezan los datos reales y su Content-Length coincide con el Content-Range que se declara.
/// Si Chromium no saltara (otra versión), una lectura con bytes virtuales pendientes los descarta y entrega datos reales.
/// </summary>
public sealed class RangedInputStream : Java.IO.InputStream
{
    private readonly Stream _inner;
    private long _virtual;
    private long _remaining;

    /// <param name="inner">Datos reales, ya posicionados en el byte <paramref name="virtualStart"/> del recurso</param>
    /// <param name="virtualStart">Byte del recurso en el que empieza <paramref name="inner"/></param>
    /// <param name="length">Bytes reales que quedan en <paramref name="inner"/>, o -1 si no se sabe</param>
    public RangedInputStream(Stream inner, long virtualStart, long length)
    {
        _inner = inner;
        _virtual = Math.Max(0, virtualStart);
        _remaining = length;
    }

    public override int Available()
    {
        if (_remaining < 0) return 0; // desconocido: Chromium no limita ni declara tamaño
        return (int)Math.Min(int.MaxValue, _virtual + _remaining);
    }

    public override long Skip(long n)
    {
        if (n <= 0) return 0;
        long skipped = 0;
        var fromVirtual = Math.Min(n, _virtual);
        _virtual -= fromVirtual;
        skipped += fromVirtual;
        n -= fromVirtual;
        if (n > 0) skipped += SkipReal(n);
        return skipped;
    }

    private long SkipReal(long n)
    {
        if (_remaining >= 0) n = Math.Min(n, _remaining);
        if (n <= 0) return 0;
        long done;
        if (_inner.CanSeek)
        {
            var target = Math.Min(_inner.Length, _inner.Position + n);
            done = target - _inner.Position;
            _inner.Position = target;
        }
        else
        {
            var buffer = new byte[81920];
            done = 0;
            while (done < n)
            {
                var read = _inner.Read(buffer, 0, (int)Math.Min(buffer.Length, n - done));
                if (read <= 0) break;
                done += read;
            }
        }
        if (_remaining >= 0) _remaining -= done;
        return done;
    }

    public override int Read()
    {
        var one = new byte[1];
        var read = Read(one, 0, 1);
        return read <= 0 ? -1 : one[0];
    }

    public override int Read(byte[]? b, int off, int len)
    {
        if (b == null) throw new Java.Lang.NullPointerException();
        if (len == 0) return 0;
        // Nadie saltó los bytes virtuales: se ignoran y se entregan los datos reales
        _virtual = 0;
        if (_remaining == 0) return -1;
        if (_remaining > 0) len = (int)Math.Min(len, _remaining);
        var read = _inner.Read(b, off, len);
        if (read <= 0) return -1;
        if (_remaining > 0) _remaining -= read;
        return read;
    }

    public override void Close()
    {
        try { _inner.Dispose(); } catch { /* ya cerrado */ }
        base.Close();
    }
}
