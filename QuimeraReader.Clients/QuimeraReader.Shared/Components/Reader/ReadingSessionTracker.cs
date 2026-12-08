namespace QuimeraReader.Shared.Components.Reader;

/// <summary>
/// Mide un rato de lectura: cuánto tiempo pasa el lector en cada página y cuántas palabras tiene. Solo cuenta las
/// páginas leídas hacia delante y a un ritmo humano: las que se pasan de largo (buscando algo) y las pausas largas
/// (el móvil olvidado en la mesa) se descartan para no falsear la velocidad.
/// </summary>
public sealed class ReadingSessionTracker
{
    /// <summary>Más de esto en una página no es leer: es una pausa.</summary>
    public const int MaxPageSeconds = 300;
    /// <summary>Páginas casi vacías (títulos, ilustraciones) no dicen nada de la velocidad.</summary>
    public const int MinPageWords = 15;
    /// <summary>Más de 900 palabras por minuto es pasar páginas, no leerlas.</summary>
    public const double MaxWordsPerSecond = 15;
    /// <summary>Velocidad de partida mientras no hay datos del usuario (lectura en silencio de un adulto).</summary>
    public const int DefaultWordsPerMinute = 230;
    /// <summary>Caracteres por palabra (con espacio y puntuación) para pasar de caracteres a palabras.</summary>
    public const double CharsPerWord = 6.0;

    private DateTime? _pageShownAt;
    private double? _pagePercentage;
    private int _pageWords;
    private long _sampledWords;
    private int _sampledPages;

    public DateTime StartedAt { get; private set; }
    public double? StartPercentage { get; private set; }
    public double? EndPercentage { get; private set; }
    public int ActiveSeconds { get; private set; }
    public int WordsRead { get; private set; }

    /// <summary>Palabras de la página (o doble página) que se ve ahora.</summary>
    public int CurrentPageWords => _pageWords;

    /// <summary>Media de palabras por página en este libro y esta pantalla (0 si aún no se midió ninguna).</summary>
    public int AveragePageWords => _sampledPages == 0 ? 0 : (int)(_sampledWords / _sampledPages);

    /// <summary>Velocidad de este rato, en cuanto hay al menos un minuto de lectura medido.</summary>
    public int? SessionWordsPerMinute => ActiveSeconds >= 60 ? (int)Math.Round(WordsRead / (ActiveSeconds / 60.0)) : null;

    public ReadingSessionTracker(DateTime nowUtc) => StartedAt = nowUtc;

    /// <summary>Se muestra una página (al abrir, al pasar o tras un salto). Su texto llega después con <see cref="SetPageWords"/>.</summary>
    public void PageShown(DateTime nowUtc, double? percentage)
    {
        _pageShownAt = nowUtc;
        _pagePercentage = percentage;
        _pageWords = 0;
    }

    public void SetPageWords(int words)
    {
        _pageWords = Math.Max(0, words);
        if (_pageWords >= MinPageWords)
        {
            _sampledWords += _pageWords;
            _sampledPages++;
        }
    }

    /// <summary>El usuario pasó de página: si leyó la anterior a un ritmo creíble, cuenta.</summary>
    public void UserTurnedPage(DateTime nowUtc, double? newPercentage)
    {
        // El progreso del rato se cuenta desde la página en la que estaba al pasar por primera vez, no desde donde
        // epub.js colocó el libro al abrirlo (a veces el principio del capítulo, antes de ir a la posición guardada)
        StartPercentage ??= _pagePercentage;
        var forward = newPercentage.HasValue && _pagePercentage.HasValue ? newPercentage > _pagePercentage : true;
        if (forward && _pageShownAt is { } shownAt && _pageWords >= MinPageWords)
        {
            var seconds = (nowUtc - shownAt).TotalSeconds;
            if (seconds > 0 && seconds <= MaxPageSeconds && _pageWords / seconds <= MaxWordsPerSecond)
            {
                ActiveSeconds += (int)Math.Round(seconds);
                WordsRead += _pageWords;
            }
        }
        if (newPercentage.HasValue && forward) EndPercentage = newPercentage;
        PageShown(nowUtc, newPercentage);
    }

    /// <summary>La app pasó a segundo plano: el tiempo que siga fuera no es lectura de esta página.</summary>
    public void Pause() => _pageShownAt = null;

    /// <summary>Empieza un rato nuevo (después de guardar el anterior), conservando la página actual y las medias.</summary>
    public void Restart(DateTime nowUtc)
    {
        StartedAt = nowUtc;
        StartPercentage = EndPercentage ?? _pagePercentage;
        EndPercentage = null;
        ActiveSeconds = 0;
        WordsRead = 0;
    }

    public static int CountWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var count = 0;
        var inWord = false;
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c)) { if (!inWord) { count++; inWord = true; } }
            else if (c != '\'' && c != '’' && c != '-') inWord = false;
        }
        return count;
    }

    /// <summary>Minutos para leer <paramref name="words"/> palabras a <paramref name="wordsPerMinute"/>.</summary>
    public static double MinutesFor(double words, int wordsPerMinute) =>
        wordsPerMinute <= 0 ? 0 : Math.Max(0, words) / wordsPerMinute;
}
