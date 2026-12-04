namespace QuimeraReader.Domain.Entities;

/// <summary>
/// Lo que un usuario lleva de un libro: estado de lectura, progreso (EPUB y audio), descarga offline y sincronización
/// con Hardcover. Solo existe la fila si el usuario tocó el libro; sin fila, el libro está sin leer para él.
/// Los libros (metadatos, archivos, sagas, universos) son globales; esto es lo único por usuario.
/// </summary>
public class UserBookState
{
    public int UserId { get; set; }
    public int BookId { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Book? Book { get; set; }

    public string? ReadingStatus { get; set; } // Unread, Reading, Read, NextToRead
    public DateTime? LastReadAt { get; set; }
    public string? CurrentEpubCfi { get; set; }
    public double? CurrentAudioPosition { get; set; }
    public int? CurrentAudioTrackNumber { get; set; }
    public double? PercentageCompleted { get; set; }
    public bool IsAvailableOffline { get; set; }
    public bool IsReadInHardcover { get; set; }
}
