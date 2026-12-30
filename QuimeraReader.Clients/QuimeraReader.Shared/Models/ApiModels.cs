namespace QuimeraReader.Shared.Models;

public record Book
{
    public int Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Isbn { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public double? AverageRating { get; init; }
    public int? RatingsCount { get; init; }
    
    public List<string> Authors { get; init; } = new();
    public List<string> Categories { get; init; } = new();
    public string? Series { get; init; }
    public string? Universe { get; init; }
    public int? SeriesId { get; init; }
    public double? SeriesVolume { get; init; }
    /// <summary>Qué cuenta SeriesVolume: "volume", "issue" o "chapter"; null si no se sabe (un EPUB, un nombre ambiguo).</summary>
    public string? SeriesNumberUnit { get; init; }
    public int? UniverseId { get; init; }
    
    public bool HasCover { get; init; }
    public bool IsAvailableOffline { get; set; }
    public bool HasEpub { get; init; }
    public bool HasAudio { get; init; }
    public bool IsAligned { get; init; }
    
    public DateTime? LastReadAt { get; set; }
    public string? CurrentEpubCfi { get; set; }
    public double? CurrentAudioPosition { get; set; }
    public int? CurrentAudioTrackNumber { get; set; }
    public System.Collections.Generic.List<AudioTrackDto> AudioTracks { get; set; } = new();
    public double? PercentageCompleted { get; set; }
    public string? ReadingStatus { get; set; }
    public string? SyncMapJson { get; set; }
    public string? EpubLocationsCache { get; set; }
    public int? TotalPages { get; set; }

    /// <summary>Formato del archivo: "epub" o el de un plugin ("comic"…). Solo llega en el detalle del libro.</summary>
    public string? Format { get; set; }
    /// <summary>Visor con el que se abre: "epub" (null en datos antiguos) o "pages" (cómic, manga).</summary>
    public string? Reader { get; set; }
    public bool IsPageBook => Reader == "pages";
    /// <summary>El formato es de un plugin desactivado o desinstalado: no se puede abrir (ver <see cref="RequiredPlugin"/>).</summary>
    public bool IsUnavailable => Reader == "unavailable";
    /// <summary>Plugin que hace falta para abrirlo, si no está activo.</summary>
    public string? RequiredPlugin { get; set; }
    /// <summary>Cómo se guarda sin conexión: "file" (EPUB, audio), "pages" (lo declara su plugin) o "none".</summary>
    public string? Offline { get; set; }
    /// <summary>Las apps guardan sus páginas para leerlo sin conexión (lo pide su plugin).</summary>
    public bool OfflinePages => Offline == "pages";
    /// <summary>Se puede descargar. Un servidor antiguo no manda Offline: entonces solo los EPUB y el audio.</summary>
    public bool CanGoOffline => Offline is null ? !IsPageBook && !IsUnavailable : Offline != "none" || HasAudio;
    /// <summary>Servicio del que salieron sus datos (p. ej. Comic Vine) y su ficha allí: se citan en el detalle.</summary>
    public string? MetadataSource { get; set; }
    public string? MetadataSourceUrl { get; set; }
    
    /// <summary>Versión de la portada en el servidor: cambia con cada portada nueva, así que la URL cambia sola.</summary>
    public long CoverVersion { get; init; }

    // Virtual URLs para el frontend (generadas por MediaController)
    public string? LocalEpubPath { get; set; }
    public string? LocalCoverPath { get; set; }
    public string? LocalAudioPath { get; set; }

    public string CoverUrl => string.IsNullOrEmpty(LocalCoverPath) ? CoverUrls.For(Id, CoverVersion) : LocalCoverPath;
    /// <summary>Miniatura del servidor (200, 300 o 600 px de ancho); la copia local si el libro está descargado.</summary>
    public string ThumbnailUrl(int width) => string.IsNullOrEmpty(LocalCoverPath) ? CoverUrls.For(Id, CoverVersion, width) : LocalCoverPath;
    public string EpubUrl => string.IsNullOrEmpty(LocalEpubPath) ? $"api/media/books/{Id}/file.epub" : LocalEpubPath;
    public string AudioUrl => string.IsNullOrEmpty(LocalAudioPath) ? $"api/media/books/{Id}/audio" : LocalAudioPath;
    public string PackageUrl => $"api/media/books/{Id}/package?format=audiobook";
}

public class AudioTrackDto
{
    public int Id { get; set; }
    public int TrackNumber { get; set; }
    public string FileName { get; set; } = "";
    // Copia offline de la pista en este dispositivo (ruta local o marcador blob: de IndexedDB); null si no se descargó
    public string? LocalPath { get; set; }
    // Duración en segundos si el servidor la conoce (se calcula al sincronizar el texto); null si no
    public double? DurationSeconds { get; set; }
}

public class UpdatePositionRequest
{
    public string? CurrentEpubCfi { get; set; }
    public double? CurrentAudioPosition { get; set; }
    public int? CurrentAudioTrackNumber { get; set; }
    public System.Collections.Generic.List<AudioTrackDto> AudioTracks { get; set; } = new();
    public double? PercentageCompleted { get; set; }
    // Hora real de lectura (UTC) para que el servidor no acepte progreso más antiguo que el que ya tiene
    public DateTime? ReadAt { get; set; }
    public string? ReadingStatus { get; set; }
    public string? SyncMapJson { get; set; }
    public string? EpubLocationsCache { get; set; }
    public int? TotalPages { get; set; }
}

public record PaginatedResult<T>
{
    public int Total { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
    public T[] Data { get; init; } = [];
    public T[] Items => Data;

    /// <summary>
    /// Solo cliente: el servidor no respondió y el resultado sale de la caché o de las descargas offline (puede venir
    /// vacío). Permite mostrar un error con "Reintentar" en vez de una biblioteca vacía.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ServerUnreachable { get; init; }
}

public record SystemSetting
{
    public string Key { get; init; } = string.Empty;
    public string Value { get; init; } = string.Empty;
}

public record Category
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? ImageUrl { get; init; }
    public int BookCount { get; init; }
    public string? SampleCoverUrl { get; init; }
}

public record Author
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? ProfileImageUrl { get; init; }
    public int BookCount { get; init; }
    public string? SampleCoverUrl { get; init; }
}

public record ScanStatus
{
    public bool IsScanning { get; set; }
    public int TotalFilesFound { get; set; }
    public int FilesProcessed { get; set; }
    public string CurrentFile { get; set; } = string.Empty;
    public List<string> UnavailableFolders { get; set; } = new();
}

public class BulkStatusUpdateRequest
{
    public List<int> BookIds { get; set; } = new();
    public string Status { get; set; } = string.Empty;
    /// <summary>Cuándo se cambió (UTC), si se envía tarde: no pisa lo leído después en otro dispositivo.</summary>
    public DateTime? ChangedAt { get; set; }
}

public class UpdateMetadataRequest
{
    public string Title { get; set; } = string.Empty;
    public string? ReadingStatus { get; set; }
    public string? SyncMapJson { get; set; }
    public List<string> Categories { get; set; } = new();
}

/// <summary>Portada elegida en el editor; con FillMissingMetadata el servidor completa lo que le falte al libro.</summary>
public class UpdateCoverRequest
{
    public string? ImageUrl { get; set; }
    public string? Provider { get; set; }
    public bool FillMissingMetadata { get; set; }
    public string? Synopsis { get; set; }
    public List<string> Categories { get; set; } = new();
    public double? Rating { get; set; }
    public int? RatingsCount { get; set; }
}

/// <summary>Una portada candidata del buscador del editor, con su tamaño real y los datos de su libro.</summary>
public class CoverSearchResult
{
    public const string EpubProvider = "EPUB";

    public string ImageUrl { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? Title { get; set; }
    public List<string> Authors { get; set; } = new();
    public string? Synopsis { get; set; }
    public List<string> Categories { get; set; } = new();
    public double? Rating { get; set; }
    public int? RatingsCount { get; set; }
    public bool AuthorMatches { get; set; }

    public bool HasExtraMetadata => !string.IsNullOrWhiteSpace(Synopsis) || Rating > 0 || Categories.Count > 0;
}

public class AnnotationDto
{
    public int Id { get; set; }
    public string CfiRange { get; set; } = string.Empty;
    public string SelectedText { get; set; } = string.Empty;
    public string? ColorHex { get; set; }
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }
    // "listen" = "Seguir escuchando aquí" (una por libro); null = marca normal
    public string? Kind { get; set; }
    public double? AudioPosition { get; set; }
    public int? AudioTrackNumber { get; set; }

    public const string ListenKind = "listen";
    public bool IsListenMarker => Kind == ListenKind;
}

public class ManagedAudioDto
{
    public int Id { get; set; }
    public string FileName { get; set; } = string.Empty;
    public bool IsMatched { get; set; }
    public int? BookId { get; set; }
    public string BookTitle { get; set; } = string.Empty;
    public int? TrackNumber { get; set; }
    public double? DurationSeconds { get; set; }
}



// Sagas y universos
public class SeriesSummary
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int? UniverseId { get; set; }
    public string? UniverseName { get; set; }
    public int BookCount { get; set; }
    public List<string> Authors { get; set; } = new();
    public string? SampleCoverUrl { get; set; }
}

public class SeriesBook
{
    public int Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public double? SeriesVolume { get; set; }
    public string? SeriesNumberUnit { get; set; }
    /// <summary>Tomo en el que se agrupó a mano este capítulo suelto.</summary>
    public double? GroupedInVolume { get; set; }
    public List<string> Authors { get; set; } = new();
    public bool HasCover { get; set; }
    public bool HasEpub { get; set; }
    public bool HasAudio { get; set; }
    public double? PercentageCompleted { get; set; }
    public string? ReadingStatus { get; set; }
    public long CoverVersion { get; set; }
    public string CoverUrl => CoverUrls.For(Id, CoverVersion);
    public string ThumbnailUrl(int width) => CoverUrls.For(Id, CoverVersion, width);
}

public class SeriesDetail
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int? UniverseId { get; set; }
    public string? UniverseName { get; set; }
    /// <summary>Libro cuya portada representa a la saga; null = la del primer volumen.</summary>
    public int? CoverBookId { get; set; }
    public List<SeriesBook> Books { get; set; } = new();
}

public class UniverseSummary
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public int SeriesCount { get; set; }
    public int BookCount { get; set; }
    public List<string> SeriesNames { get; set; } = new();
    public string? SampleCoverUrl { get; set; }
}

public class UniverseDetail
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public List<SeriesDetail> Series { get; set; } = new();
    public List<SeriesBook> StandaloneBooks { get; set; } = new();
}

public class UniverseSuggestion
{
    public string Author { get; set; } = string.Empty;
    public List<SeriesSummary> Series { get; set; } = new();
}

/// <summary>
/// URLs de portada con la misma forma que las construye el servidor (Application/Common/CoverUrls.cs):
/// la versión (?v=) permite cachearlas como inmutables y una portada nueva es otra URL.
/// </summary>
public static class CoverUrls
{
    public const int CardWidth = 300;
    public const int LargeWidth = 600;

    public static string For(int bookId, long version, int? width = null) =>
        width is int w ? $"api/media/books/{bookId}/cover?v={version}&w={w}" : $"api/media/books/{bookId}/cover?v={version}";
}

/// <summary>Índice de un libro de páginas (GET api/media/books/{id}/pages). Direction: "ltr" o "rtl" (manga).</summary>
/// Flow: "paged", "continuous" (cascada, p. ej. webtoon) o null si el archivo no lo indica.
public record PageManifestDto(string Format, int PageCount, string Direction, string? Flow = null);
