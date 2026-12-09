using System;
using System.Collections.Generic;

namespace QuimeraReader.Application.Books.DTOs;

public record BookDto
{
    public int Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public string? Isbn { get; init; }
    public string? Description { get; init; }
    public double? AverageRating { get; init; }
    public string? ProcessingStatus { get; init; }
    
    public List<string> Authors { get; init; } = new();
    public List<string> Categories { get; init; } = new();
    public string? Series { get; init; }
    public string? Universe { get; init; }
    
    public bool IsAvailableOffline { get; init; }
    public bool HasCover { get; init; }
    /// <summary>Versión de la portada: va en su URL (?v=) para poder cachearla como inmutable.</summary>
    public long CoverVersion { get; init; }
    public bool HasEpub { get; init; }
    public bool HasAudio { get; init; }
    public bool IsAligned { get; init; }
    
    public DateTime? LastReadAt { get; init; }
    public string? CurrentEpubCfi { get; init; }
    public double? CurrentAudioPosition { get; init; }
    public int? CurrentAudioTrackNumber { get; init; }
    public double? PercentageCompleted { get; init; }
    public string? ReadingStatus { get; init; }
    public string? EpubLocationsCache { get; init; }
    public int? TotalPages { get; init; }

    /// <summary>Formato ("epub", "comic"…) y visor ("epub" o "pages"): los rellena la API, que conoce los plugins.</summary>
    public string? Format { get; init; }
    public string? Reader { get; init; }
    /// <summary>Plugin que hace falta para abrirlo si está desactivado o desinstalado (Reader = "unavailable").</summary>
    public string? RequiredPlugin { get; init; }
    /// <summary>Cómo se guarda para leer sin conexión: "file", "pages" (lo decide su plugin) o "none".</summary>
    public string? Offline { get; init; }
    /// <summary>Servicio del que salieron sus datos y su ficha allí, para citarlo.</summary>
    public string? MetadataSource { get; init; }
    public string? MetadataSourceUrl { get; init; }

    /// <summary>Ruta del archivo, solo para deducir Format y Reader en la API: nunca sale del servidor.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? FilePath { get; init; }
}

public record PaginatedListDto<T>
{
    public int Total { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
    public List<T> Data { get; init; } = new();
}

public record AuthorDto
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? ProfileImageUrl { get; init; }
    public int BookCount { get; init; }
    public string? SampleCoverUrl { get; init; }
}

public record CategoryDto
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public bool IsUserGenerated { get; init; }
    public int BookCount { get; init; }
    public string? SampleCoverUrl { get; init; }
}

public class ManagedAudioDto
{
    public int Id { get; set; }
    public string FileName { get; set; } = string.Empty;
    public bool IsMatched { get; set; }
    public int? BookId { get; set; }
    public string BookTitle { get; set; } = string.Empty;
    // Solo para pistas asignadas: número de pista dentro del libro y duración (si se conoce)
    public int? TrackNumber { get; set; }
    public double? DurationSeconds { get; set; }
}
