using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace QuimeraReader.Shared.Components.Reader;

/// <summary>
/// Encuentra la frase del audio que corresponde a un texto del libro (página visible o selección). Lógica pura, sin
/// Blazor ni JS: este archivo se compila también en los tests.
/// </summary>
internal static class AudioTextMatcher
{
    public static string Normalize(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var normalized = input.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        foreach (var c in normalized)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat != UnicodeCategory.NonSpacingMark && char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Busca el mejor segmento de audio que coincida con un texto seleccionado o visible en la página,
    /// evitando el falso positivo de palabras sueltas ("Sí", "No", "El") en el Capítulo 1.
    /// </summary>
    public static SyncSegment? FindBest(IReadOnlyList<SyncSegment> segments, string rawTargetText, double hintPercentage = -1, int spineIndex = -1)
    {
        if (segments.Count == 0 || string.IsNullOrWhiteSpace(rawTargetText))
            return null;

        var searchNorm = Normalize(rawTargetText);
        if (searchNorm.Length < 3) return null;

        SyncSegment? bestCandidate = null;
        double bestScore = 0;

        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            var segNorm = Normalize(seg.Text);
            if (segNorm.Length < 3) continue;

            // Combinar con el segmento siguiente por si la frase seleccionada cruza el límite entre 2 segmentos de Whisper
            string combinedNorm = segNorm;
            if (i + 1 < segments.Count)
            {
                combinedNorm += Normalize(segments[i + 1].Text);
            }

            double score = 0;

            if (segNorm.Contains(searchNorm))
            {
                // La selección completa está dentro de este segmento
                score = searchNorm.Length * 3.0;
            }
            else if (combinedNorm.Contains(searchNorm))
            {
                // La selección cruza entre el segmento i y el i+1
                score = searchNorm.Length * 2.8;
            }
            else if (segNorm.Length >= 14 && searchNorm.Contains(segNorm))
            {
                // El segmento completo (al menos 14 caracteres alfanuméricos, evitando "sí", "no", "él") está contenido en el texto visible/seleccionado
                score = segNorm.Length * 2.5;
            }
            else
            {
                // Comparación por prefijos/subcadenas de al menos 16 caracteres
                int probeLen = Math.Min(24, Math.Min(searchNorm.Length, combinedNorm.Length));
                if (probeLen >= 12)
                {
                    var probe = searchNorm.Substring(0, probeLen);
                    if (combinedNorm.Contains(probe))
                    {
                        score = probeLen * 2.0;
                    }
                }
            }

            if (score > 0)
            {
                // Desempate por cercanía al porcentaje actual del libro si está disponible
                if (hintPercentage >= 0)
                {
                    // Por orden de frase, no por segundos: en un audiolibro de varias partes cada una vuelve a empezar en 0
                    double segPct = 100.0 * i / segments.Count;
                    double distancePenalty = Math.Abs(segPct - hintPercentage) * 0.15;
                    score = Math.Max(1.0, score - distancePenalty);
                }

                // Del capítulo que se está leyendo: gana a la misma frase en otro capítulo
                if (spineIndex >= 0 && seg.SpineIndex == spineIndex) score *= 1.5;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestCandidate = seg;
                }
            }
        }

        return bestCandidate;
    }

    // Cuántas frases de audio se recorren desde el inicio de la página buscando la selección (una página son ~10-30)
    private const int SelectionSearchSegments = 60;

    /// <summary>La primera frase desde el inicio de la página (misma pista) que contiene el texto seleccionado.</summary>
    public static SyncSegment? FindNear(IReadOnlyList<SyncSegment> segments, string selectedText, SyncSegment pageAnchor)
    {
        var selection = Normalize(selectedText);
        if (selection.Length < 3) return null;
        // Selecciones largas: basta con su principio (puede cruzar varias frases)
        var probe = selection.Length > 24 ? selection.Substring(0, 24) : selection;

        int start = Math.Max(0, IndexOf(segments, pageAnchor) - 1);
        for (int i = start; i < segments.Count && i < start + SelectionSearchSegments; i++)
        {
            var seg = segments[i];
            if (seg.TrackNumber != pageAnchor.TrackNumber) break;
            var text = Normalize(seg.Text);
            var withNext = i + 1 < segments.Count && segments[i + 1].TrackNumber == seg.TrackNumber
                ? text + Normalize(segments[i + 1].Text)
                : text;
            if (text.Contains(probe)) return seg;
            // Cruza al principio de la frase siguiente: empieza en esta
            if (withNext.Contains(probe) && !Normalize(segments[i + 1].Text).Contains(probe)) return seg;
        }
        return null;
    }

    /// <summary>
    /// La frase que más se parece al comienzo de la página suele ser la que empieza después (la página arranca a mitad
    /// de una frase del audio), y se saltaban sus primeras palabras. Se retrocede a la frase que contiene las primeras
    /// palabras de la página: el audio arranca así en el inicio de la página o un poco antes.
    /// </summary>
    public static SyncSegment? WithPageOpening(IReadOnlyList<SyncSegment> segments, SyncSegment best, string visibleText)
    {
        var words = visibleText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var opening = Normalize(string.Join(" ", words.Take(4)));
        if (opening.Length < 6) return null;

        int index = IndexOf(segments, best);
        for (int back = 0; back <= 2 && index - back >= 0; back++)
        {
            var candidate = segments[index - back];
            if (candidate.TrackNumber != best.TrackNumber) break;
            if (Normalize(candidate.Text).Contains(opening)) return candidate;
        }
        return null;
    }

    private static int IndexOf(IReadOnlyList<SyncSegment> segments, SyncSegment value)
    {
        for (int i = 0; i < segments.Count; i++) if (ReferenceEquals(segments[i], value)) return i;
        return -1;
    }
}
