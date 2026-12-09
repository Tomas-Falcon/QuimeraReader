namespace QuimeraReader.Shared.Components.Reader;

/// <summary>
/// Posición en un libro de páginas (cómic, manga). Viaja en el mismo campo que el CFI de un EPUB
/// (UserBookState.CurrentEpubCfi) como "page:N", con N desde 1: así se sincroniza entre dispositivos con las mismas
/// reglas que el EPUB (gana la lectura más reciente) sin cambiar el modelo de datos.
/// </summary>
public static class PageLocation
{
    public const string Prefix = "page:";

    public static string Format(int pageIndex) => $"{Prefix}{pageIndex + 1}";

    /// <summary>Índice (desde 0) de una posición "page:N"; null si no es una posición de página.</summary>
    public static int? Parse(string? location)
    {
        if (string.IsNullOrEmpty(location) || !location.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        return int.TryParse(location.AsSpan(Prefix.Length), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= 1 ? n - 1 : null;
    }

    /// <summary>
    /// Página donde abrir: la guardada; si no hay (p. ej. el progreso venía de otra versión) la que corresponde al
    /// porcentaje; y siempre dentro del libro.
    /// </summary>
    public static int Resolve(string? location, double? percentage, int pageCount)
    {
        if (pageCount <= 0) return 0;
        var index = Parse(location)
                    // Inverso exacto de Percentage ((última + 1) / total): se redondea porque el porcentaje guardado va
                    // redondeado a 2 decimales (33,33 % de 3 páginas es 0,9999 páginas, no 0)
                    ?? (percentage is > 0 and var p ? (int)Math.Round(p / 100.0 * pageCount, MidpointRounding.AwayFromZero) - 1 : 0);
        return Math.Clamp(index, 0, pageCount - 1);
    }

    /// <summary>Porcentaje leído con la última página visible: llegar a la última página es el 100 %.</summary>
    public static double Percentage(int lastVisiblePageIndex, int pageCount) =>
        pageCount <= 0 ? 0 : Math.Round(Math.Clamp((lastVisiblePageIndex + 1) * 100.0 / pageCount, 0, 100), 2);
}

/// <summary>Cómo se ajusta la página a la pantalla.</summary>
public enum PageFit
{
    /// <summary>La página entera a la vista (ajustar al alto).</summary>
    Height,
    /// <summary>La página ocupa el ancho y se desplaza en vertical (cómodo en el móvil en vertical).</summary>
    Width,
}

/// <summary>Una o dos páginas que se ven a la vez, en orden de lectura.</summary>
public sealed record Spread(IReadOnlyList<int> Pages)
{
    public int First => Pages[0];
    public int Last => Pages[^1];
}

/// <summary>
/// Reparte las páginas en pliegos. En doble página la portada va sola (como en el libro impreso) y las páginas
/// anchas (ya son una doble página escaneada) también; el resto, de dos en dos.
/// </summary>
public static class SpreadLayout
{
    /// <summary>A partir de esta proporción ancho/alto una página se considera doble.</summary>
    public const double WidePageRatio = 1.0;

    /// <summary>Ancho mínimo (CSS px) y orientación apaisada para mostrar doble página en modo automático.</summary>
    public const int DoublePageMinWidth = 900;

    public static bool ShouldUseDoublePage(double viewportWidth, double viewportHeight) =>
        viewportWidth >= DoublePageMinWidth && viewportWidth > viewportHeight;

    public static IReadOnlyList<Spread> Build(int pageCount, bool doublePage, IReadOnlySet<int>? widePages = null)
    {
        var spreads = new List<Spread>();
        if (pageCount <= 0) return spreads;
        if (!doublePage)
        {
            for (var i = 0; i < pageCount; i++) spreads.Add(new Spread([i]));
            return spreads;
        }

        spreads.Add(new Spread([0]));
        var page = 1;
        while (page < pageCount)
        {
            var wide = widePages?.Contains(page) == true;
            var nextWide = widePages?.Contains(page + 1) == true;
            if (wide || nextWide || page + 1 >= pageCount)
            {
                spreads.Add(new Spread([page]));
                page++;
            }
            else
            {
                spreads.Add(new Spread([page, page + 1]));
                page += 2;
            }
        }
        return spreads;
    }

    /// <summary>Pliego que contiene <paramref name="pageIndex"/> (el primero si la página no existe).</summary>
    public static int IndexOf(IReadOnlyList<Spread> spreads, int pageIndex)
    {
        for (var i = 0; i < spreads.Count; i++)
            if (spreads[i].Pages.Contains(pageIndex)) return i;
        return pageIndex >= 0 && spreads.Count > 0 && pageIndex > spreads[^1].Last ? spreads.Count - 1 : 0;
    }
}

/// <summary>
/// Qué hace un toque o un deslizamiento según el sentido de lectura. En manga (derecha a izquierda) la página
/// siguiente está a la izquierda: tocar el borde izquierdo o deslizar hacia la derecha avanza.
/// </summary>
public static class PageGestures
{
    /// <summary>+1 avanzar, -1 retroceder, 0 mostrar u ocultar los controles (toque en el centro).</summary>
    public static int Tap(double xFraction, bool rightToLeft)
    {
        if (xFraction is >= 0.3 and <= 0.7) return 0;
        var towardsRight = xFraction > 0.7;
        return towardsRight != rightToLeft ? 1 : -1;
    }

    /// <summary>Deslizar el dedo hacia la izquierda (<paramref name="deltaX"/> negativo) pasa página en occidental.</summary>
    public static int Swipe(double deltaX, bool rightToLeft) =>
        deltaX == 0 ? 0 : (deltaX < 0) != rightToLeft ? 1 : -1;

    /// <summary>Flecha derecha: siguiente en occidental, anterior en manga (la flecha apunta hacia donde se va).</summary>
    public static int Arrow(bool rightArrow, bool rightToLeft) => rightArrow != rightToLeft ? 1 : -1;
}

/// <summary>Forma de pasar las páginas en el visor.</summary>
public enum ReadingMode
{
    /// <summary>Página a página en horizontal (con doble página en pantallas anchas).</summary>
    Paged,
    /// <summary>En cascada: todas las páginas una debajo de otra y se baja con el dedo o la rueda (webtoon).</summary>
    Cascade,
}

/// <summary>Qué forma de lectura usar al abrir un libro.</summary>
public static class ReadingModes
{
    /// <summary>A partir de esta proporción alto/ancho una página es una tira de webtoon: se lee en cascada.</summary>
    public const double TallPageRatio = 2.2;

    public static string ToKey(ReadingMode mode) => mode == ReadingMode.Cascade ? "cascade" : "paged";

    public static ReadingMode? FromKey(string? key) => key switch
    {
        "cascade" => ReadingMode.Cascade,
        "paged" => ReadingMode.Paged,
        _ => null,
    };

    /// <summary>
    /// Lo que eligió el lector para este libro gana; si no eligió, lo que indica el archivo (un webtoon, en cascada); y
    /// si no, página a página. La forma elegida en otro libro no cuenta: un cómic normal se abría en cascada (donde las
    /// flechas no pasan página) solo porque la última elección fue en un webtoon. Las tiras muy altas pasan a cascada
    /// aparte (<see cref="IsTallPage"/>).
    /// </summary>
    public static ReadingMode Resolve(string? bookChoice, string? fileFlow) =>
        FromKey(bookChoice)
        ?? (fileFlow switch { "continuous" => ReadingMode.Cascade, "paged" => ReadingMode.Paged, _ => (ReadingMode?)null })
        ?? ReadingMode.Paged;

    /// <summary>Una página mucho más alta que ancha (tira de webtoon).</summary>
    public static bool IsTallPage(double width, double height) => width > 0 && height / width >= TallPageRatio;
}
