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
    
    // Progreso de lectura HEREDADO (de antes de los usuarios). La app ya no lo lee ni lo escribe: el estado vive en
    // UserBookState y ClaimLegacyData lo copia al primer administrador. Se conserva una versión por si hay que volver atrás.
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
    /// <summary>Qué cuenta SeriesVolume: "volume", "issue" o "chapter"; null si no se sabe (un EPUB, un nombre ambiguo).</summary>
    public string? SeriesNumberUnit { get; set; }

    // [NotMapped]: solo existen en el servidor (AppDbContext las mapea); las BD locales de los clientes comparten el modelo.
    /// <summary>La saga se corrigió a mano (aunque sea para quitarla): ni el escáner ni el relleno la vuelven a poner.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool SeriesEditedByUser { get; set; }
    /// <summary>Tomo en el que el usuario agrupó este capítulo suelto. El capítulo conserva su número y su archivo.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public double? GroupedInVolume { get; set; }
    /// <summary>Libros con el mismo valor son ediciones de una misma obra (otra traducción, otra editorial).</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string? EditionGroup { get; set; }

    // Universo de un libro suelto (sin saga) p. ej. "Animales fantásticos" en el mundo de Harry Potter.
    // Los libros de una saga heredan el universo de la saga (Series.UniverseId).
    public int? UniverseId { get; set; }
    public Universe? Universe { get; set; }

    // Metadata Tracking
    public bool IsMetadataComplete { get; set; } = false;

    /// <summary>
    /// Servicio del que salieron los metadatos o la portada ("Comic Vine", "Google Books"…) y la ficha del libro allí.
    /// La ficha del libro los cita: algunos servicios lo exigen en sus condiciones de uso.
    /// </summary>
    public string? MetadataSource { get; set; }
    public string? MetadataSourceUrl { get; set; }
    
    // Sincronización
    public bool IsReadInHardcover { get; set; }

    // Relations
    public ICollection<BookAuthor> Authors { get; set; } = new List<BookAuthor>();
    public ICollection<BookCategory> Categories { get; set; } = new List<BookCategory>();
    public ICollection<BookAudioTrack> AudioTracks { get; set; } = new List<BookAudioTrack>();
    public ICollection<BookAnnotation> Annotations { get; set; } = new List<BookAnnotation>();
    /// <summary>
    /// Estado de lectura de cada usuario (una fila por usuario que tocó el libro). Solo existe en el servidor:
    /// [NotMapped] para que las BD locales de los clientes (mismo modelo) no la vean; el servidor la mapea explícitamente.
    /// </summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    [System.Text.Json.Serialization.JsonIgnore]
    public ICollection<UserBookState> UserStates { get; set; } = new List<UserBookState>();
    public bool IsAvailableOffline { get; set; } = false;
    public SyncMap? SyncMap { get; set; }
}
