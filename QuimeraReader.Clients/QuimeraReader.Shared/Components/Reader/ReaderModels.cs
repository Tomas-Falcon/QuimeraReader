namespace QuimeraReader.Shared.Components.Reader;

/// <summary>
/// Opciones de maquetación del lector EPUB (panel "Aa"). Se envían tal cual a epubInterop.js (setLayoutPrefs),
/// que las espera en camelCase, y se guardan en localStorage (quimera_reader_*).
/// </summary>
public sealed class ReaderLayoutPrefs
{
    public static readonly double[] LineHeights = { 1.4, 1.6, 1.8 };
    public static readonly string[] Measures = { "narrow", "medium", "wide" };
    public static readonly string[] Aligns = { "original", "justify", "left" };

    public int FontSize { get; set; } = 100;
    public double LineHeight { get; set; } = 1.6;
    /// <summary>Ancho de columna: "narrow" (~55 caracteres), "medium" (~66) o "wide" (~80).</summary>
    public string Measure { get; set; } = "medium";
    /// <summary>"original" (la del libro), "justify" o "left".</summary>
    public string Align { get; set; } = "original";
    public bool Hyphens { get; set; } = true;
    /// <summary>"auto": dos páginas si la pantalla es lo bastante ancha; "none": siempre una.</summary>
    public string Spread { get; set; } = "auto";

    public ReaderLayoutPrefs Clone() => (ReaderLayoutPrefs)MemberwiseClone();
}

/// <summary>Entrada del índice del libro (aplanado), tal como la devuelve getToc() de epubInterop.js.</summary>
public sealed class ReaderTocEntry
{
    public string Label { get; set; } = string.Empty;
    public string Href { get; set; } = string.Empty;
    public int Level { get; set; }
    public int SpineIndex { get; set; } = -1;
}
