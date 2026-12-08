namespace QuimeraReader.Domain.Entities;

/// <summary>
/// Un rato de lectura de un usuario en un libro: cuánto tiempo leyó de verdad (sin pausas largas) y cuántas palabras
/// pasaron por delante. Sirve para estimar su velocidad de lectura ("quedan 12 min del capítulo") en todos sus
/// dispositivos y, más adelante, para rachas y estadísticas.
/// </summary>
public class ReadingSession
{
    public long Id { get; set; }
    public int UserId { get; set; }
    public int BookId { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime EndedAt { get; set; }
    /// <summary>Segundos leyendo (se descartan las páginas pasadas de largo y las pausas largas).</summary>
    public int ActiveSeconds { get; set; }
    /// <summary>Palabras de las páginas leídas en esos segundos.</summary>
    public int WordsRead { get; set; }
    public double? StartPercentage { get; set; }
    public double? EndPercentage { get; set; }
}
