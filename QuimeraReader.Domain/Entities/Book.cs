namespace QuimeraReader.Domain.Entities;

public class Book
{
    public int Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? ProcessingStatus { get; set; } // mapped to frontend's processing_status (e.g., "SYNCED")
    
    public string? Isbn { get; set; }
    public string? Description { get; set; }
    public double? AverageRating { get; set; }
    /// <summary>Votos de AverageRating: decide qué puntuación gana (la que más gente votó).</summary>
    public int? RatingsCount { get; set; }
    public int? TotalPages { get; set; }

    // Local File Paths
    public string EpubFilePath { get; set; } = string.Empty;
    public string? SourceFilePath { get; set; } // Tracks original path for LeaveInPlace mode
    /// <summary>SHA-256 del EPUB: identifica el mismo archivo aunque cambie de ruta o se descargue dos veces.</summary>
    public string? ContentHash { get; set; }
    public string? CoverImagePath { get; set; }
    /// <summary>
    /// Cambia cada vez que cambia la portada (ruta o bytes). Va en la URL de la portada (?v=) para que el navegador
    /// pueda cachearla como inmutable: una portada nueva es una URL nueva.
    /// </summary>
    public long CoverVersion { get; set; }

    /// <summary>Marca la portada como cambiada aunque la ruta sea la misma (se reescribió el archivo).</summary>
    public void MarkCoverChanged() => CoverVersion = Math.Max(CoverVersion + 1, DateTime.UtcNow.Ticks);
    
    // Reading Progress
    public DateTime? LastReadAt { get; set; }
    public string? ReadingStatus { get; set; } // Unread, Reading, Read, NextToRead
    public string? CurrentEpubCfi { get; set; }
    public string? EpubLocationsCache { get; set; } // JSON cache of epub.js locations
    public double? CurrentAudioPosition { get; set; }
    public int? CurrentAudioTrackNumber { get; set; }
    public double? PercentageCompleted { get; set; }

    // Series/Sagas
    public int? SeriesId { get; set; }
    public Series? Series { get; set; }
    public double? SeriesVolume { get; set; } // Puede ser 1.5, etc.

    // Universo de un libro suelto (sin saga) p. ej. "Animales fantásticos" en el mundo de Harry Potter.
    // Los libros de una saga heredan el universo de la saga (Series.UniverseId).
    public int? UniverseId { get; set; }
    public Universe? Universe { get; set; }

    // Metadata Tracking
    public bool IsMetadataComplete { get; set; } = false;
    
    // Sincronización
    public bool IsReadInHardcover { get; set; }

    // Relations
    public ICollection<BookAuthor> Authors { get; set; } = new List<BookAuthor>();
    public ICollection<BookCategory> Categories { get; set; } = new List<BookCategory>();
    public ICollection<BookAudioTrack> AudioTracks { get; set; } = new List<BookAudioTrack>();
    public ICollection<BookAnnotation> Annotations { get; set; } = new List<BookAnnotation>();
    public bool IsAvailableOffline { get; set; } = false;
    public SyncMap? SyncMap { get; set; }
}
