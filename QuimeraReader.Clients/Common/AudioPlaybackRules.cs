using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace QuimeraReader.Clients.Common;

/// <summary>
/// Reglas puras del reproductor de audiolibros (sin Blazor ni JS), compartidas por el lector (QuimeraReader.Shared)
/// y los tests. Este archivo se compila enlazado en ambos proyectos.
/// </summary>
internal static class AudioPlaybackRules
{
    /// <summary>Dos posiciones de audio a menos de esto (en la misma pista) son "la misma".</summary>
    public const double SamePositionToleranceSeconds = 5;

    public static bool IsSameAudioPosition(double? a, int? aTrack, double? b, int? bTrack, double toleranceSeconds = SamePositionToleranceSeconds)
    {
        if (!a.HasValue || !b.HasValue) return false;
        int trackA = aTrack is > 0 ? aTrack.Value : 1;
        int trackB = bTrack is > 0 ? bTrack.Value : 1;
        return trackA == trackB && Math.Abs(a.Value - b.Value) <= toleranceSeconds;
    }

    /// <summary>
    /// ¿Manda la marca "Seguir escuchando aquí" sobre la posición guardada al abrir el libro?
    /// Sí si es más nueva que la última lectura guardada, o si desde entonces el audio no se movió (solo se pasaron
    /// páginas, que no tocan la posición de audio mientras hay marca). No si el audio avanzó o retrocedió después de
    /// fijarla (p. ej. se escuchó en otro dispositivo): esa marca está obsoleta.
    /// </summary>
    public static bool ShouldApplyListenMarker(
        DateTime markerCreatedAt, double? markerAudioPosition, int? markerTrack,
        DateTime? lastReadAt, double? savedAudioPosition, int? savedTrack)
    {
        if (!markerAudioPosition.HasValue) return true; // marca sin audio: solo señala el texto
        if (!lastReadAt.HasValue || markerCreatedAt >= lastReadAt.Value) return true;
        if (!savedAudioPosition.HasValue) return true;
        return IsSameAudioPosition(markerAudioPosition, markerTrack, savedAudioPosition, savedTrack);
    }

    /// <summary>
    /// Al guardar una página leída con el audio parado, ¿se recalcula la posición de audio a partir del texto de la
    /// página? Solo si el usuario pasó de página desde la última sincronización. Los saltos programáticos (sincronizar
    /// el EPUB con el audio, recolocar el texto) no cuentan: si no, el audio retrocedía al principio de la página.
    /// </summary>
    public static bool ShouldDeriveAudioFromPage(bool isPlaying, bool hasListenMarker, bool userMovedPageSinceSync)
        => !isPlaying && !hasListenMarker && userMovedPageSinceSync;

    // ---------- Variantes de una misma pista (voice / mix / alt...) ----------

    // Sufijos que indican otra versión del mismo audio, no otra parte del libro
    private static readonly Regex VariantSuffix = new(
        @"(?:[\s_\-.]+[\(\[]?|[\(\[])(voice|voz|vocals?|narration|narracion|narración|narrated|mix|mixed|alt|alternate|alternative|alternativ[oa]|version|versión|ver|v\d{1,2}|take\d{0,2}|music|musica|música|nomusic|no[\s_\-]music|sin[\s_\-]?musica|sin[\s_\-]?música|clean|dry|wet|master|remaster(?:ed)?|instrumental|bgm|sfx|fx|original|orig|edit)[\)\]]?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Separators = new(@"[\s_\-.\(\)\[\]]+", RegexOptions.CultureInvariant);

    /// <summary>Nombre base (sin extensión ni sufijo de variante, en minúsculas) y si tenía sufijo de variante.</summary>
    public static (string BaseName, bool HasVariantSuffix) SplitVariantName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return ("", false);
        var name = fileName.Trim();
        var dot = name.LastIndexOf('.');
        if (dot > 0 && name.Length - dot <= 5) name = name.Substring(0, dot);

        bool hasSuffix = false;
        var match = VariantSuffix.Match(name);
        // El sufijo no puede ser el nombre entero ("mix.mp3")
        if (match.Success && match.Index > 0)
        {
            name = name.Substring(0, match.Index);
            hasSuffix = true;
        }
        var baseName = Separators.Replace(name, " ").Trim().ToLowerInvariant();
        return (baseName, hasSuffix);
    }

    /// <summary>Duraciones parecidas: a menos de 10 s o del 3 % de la más larga. Si falta alguna, no se descarta.</summary>
    public static bool SimilarDuration(double? a, double? b)
    {
        if (!a.HasValue || !b.HasValue || a <= 0 || b <= 0) return true;
        var tolerance = Math.Max(10, Math.Max(a.Value, b.Value) * 0.03);
        return Math.Abs(a.Value - b.Value) <= tolerance;
    }

    public sealed record TrackInfo(int TrackNumber, string? FileName, double? DurationSeconds);

    /// <summary>Una "parte" del audiolibro: la pista principal y, si las hay, sus versiones alternativas.</summary>
    public sealed class TrackGroup
    {
        public TrackGroup(IReadOnlyList<int> members) => Members = members;
        /// <summary>Números de pista, de menor a mayor; el primero es la versión principal.</summary>
        public IReadOnlyList<int> Members { get; }
        public int Primary => Members[0];
        public bool HasVariants => Members.Count > 1;
        public bool Contains(int trackNumber) => Members.Contains(trackNumber);
    }

    /// <summary>
    /// Agrupa las pistas de un libro: dos pistas con el mismo nombre base, alguna con sufijo de variante
    /// (Project2_voice.mp3 / Project2_mix.mp3) y duración parecida son versiones del mismo audio, no partes
    /// consecutivas. El reproductor encadena solo un miembro de cada grupo. No modifica los datos: se calcula al vuelo.
    /// </summary>
    public static IReadOnlyList<TrackGroup> GroupTracks(IEnumerable<TrackInfo> tracks)
    {
        var ordered = tracks.GroupBy(t => t.TrackNumber).Select(g => g.First()).OrderBy(t => t.TrackNumber).ToList();
        var groups = new List<(string Base, List<TrackInfo> Members, bool AnySuffix)>();

        foreach (var track in ordered)
        {
            var (baseName, hasSuffix) = SplitVariantName(track.FileName);
            int index = -1;
            if (baseName.Length > 0)
            {
                index = groups.FindIndex(g => g.Base == baseName
                                              && (hasSuffix || g.AnySuffix)
                                              && g.Members.All(m => SimilarDuration(m.DurationSeconds, track.DurationSeconds)));
            }

            if (index >= 0)
            {
                var g = groups[index];
                g.Members.Add(track);
                groups[index] = (g.Base, g.Members, g.AnySuffix || hasSuffix);
            }
            else
            {
                groups.Add((baseName, new List<TrackInfo> { track }, hasSuffix));
            }
        }

        return groups
            .Select(g => new TrackGroup(g.Members.Select(m => m.TrackNumber).ToList()))
            .OrderBy(g => g.Primary)
            .ToList();
    }
}
