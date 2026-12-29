using System.Text.Json.Serialization;

namespace QuimeraReader.Shared.Components.Reader;

/// <summary>Una frase del audio con su texto y sus tiempos (mapa de sincronización).</summary>
public class SyncSegment
{
    [JsonPropertyName("trackNumber")]
    public int TrackNumber { get; set; } = 1;

    [JsonPropertyName("spineIndex")]
    public int? SpineIndex { get; set; }

    [JsonPropertyName("chapterHref")]
    public string? ChapterHref { get; set; }

    [JsonPropertyName("start")]
    public double Start { get; set; }

    [JsonPropertyName("end")]
    public double End { get; set; }

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;
}
